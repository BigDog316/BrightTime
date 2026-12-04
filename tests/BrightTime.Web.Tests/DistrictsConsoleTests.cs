using System.Net;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// District connections in the console (D158). Off for the county at first, with nothing to fill
/// in. An organiser turns them on and records a connection with its agreement; the page won't
/// offer them the switch, because they made the last change, and a second organiser switches it
/// on. Turning the county's switch off switches it off again. A provider's admin can't reach the page.
/// A OneRoster connection shows what a sync still needs, and once it's ready and on, a button to
/// sync now and how the last run went, in counts (D160).
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class DistrictsConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;
    private const string SecondOrganiser = "organiser2@kettle.example.org";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task One_organiser_records_a_connection_and_another_switches_it_on()
    {
        RequireDatabase();
        string name = "Kettle roster files " + Guid.NewGuid().ToString("N")[..8];
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/districts")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("[districts.");
        organiser.Html.ShouldContain("href=\"/organiser/districts\"");
        Shown(organiser.Html).ShouldContain("District connections are off.");
        organiser.Html.ShouldNotContain("name=\"new-name\"");

        (await organiser.PostAsync("/organiser/districts", "county", ("county", "on"))).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/districts?done=county_on");
        await organiser.GetAsync("/organiser/districts");
        organiser.Html.ShouldContain("name=\"new-name\"");
        organiser.Html.ShouldContain("name=\"new-profile\"", Case.Sensitive, "an Ed-Fi connection's API Profile (D166)");
        organiser.Html.ShouldContain("name=\"new-host-key\"", Case.Sensitive, "a file drop's host key (D170)");
        Guid district = await db.ScalarAsync<Guid>("select id from platform.school_district order by name limit 1");
        (await organiser.PostAsync("/organiser/districts", "create",
                ("new-name", name), ("new-provider", "oneroster"), ("new-district", district.ToString()),
                ("new-address", "https://roster.example.org/ims/oneroster"),
                ("new-purpose", "Matching enrolled students to the county's free after-school places by school and grade."),
                ("new-element", "student_id"), ("new-element", "grade"),
                ("new-reference", "DPA-" + name), ("new-signed", today.AddDays(-5).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)), ("new-expires", today.AddYears(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)),
                ("new-contact-name", "Pat Reyes"), ("new-contact-email", "privacy@kcsd.example.org")))
            .Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=created");
        Guid id = await db.ScalarAsync<Guid>("select id from integration.district_connection where display_name = @n", ("n", name));
        (await db.ScalarAsync<string>("select array_to_string(data_elements, ',') || ' ' || is_enabled from integration.district_connection where id = @id", ("id", id)))
            .ShouldBe("student_id,grade false");

        // Whoever recorded it isn't offered the switch.
        await organiser.GetAsync("/organiser/districts");
        string page = Shown(organiser.Html);
        page.ShouldContain(name);
        page.ShouldContain("someone else has to check it and switch it on");
        organiser.Html.ShouldNotContain($"value=\"on-{id}\"");

        using Browser second = db.NewBrowser();
        await second.SignInAsync(SecondOrganiser);
        await second.GetAsync("/organiser/districts");
        (await second.PostAsync("/organiser/districts", "on-" + id)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=enabled");
        (await db.ScalarAsync<bool>("select is_enabled from integration.district_connection where id = @id", ("id", id))).ShouldBeTrue();

        // Turning the county's switch off switches it off.
        await second.GetAsync("/organiser/districts");
        (await second.PostAsync("/organiser/districts", "county", ("county", "off"))).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/districts?done=county_off");
        (await db.ScalarAsync<string>("select is_enabled || ' ' || switched_off_reason from integration.district_connection where id = @id", ("id", id)))
            .ShouldBe("false organiser");
        await second.GetAsync("/organiser/districts?done=county_off");
        Shown(second.Html).ShouldContain("every connection is switched off");

        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage denied = await provider.GetAsync("/organiser/districts");
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/access-denied");
    }

    [Fact]
    public async Task A_ready_oneroster_connection_can_be_synced_now_and_shows_its_last_run()
    {
        RequireDatabase();
        string name = "Kettle OneRoster " + Guid.NewGuid().ToString("N")[..8];
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        string Day(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        await db.ScalarAsync<long>("with gone as (delete from integration.district_connection where provider = 'oneroster' and district_id is null returning 1) select count(*) from gone");
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        await organiser.GetAsync("/organiser/districts");
        await organiser.PostAsync("/organiser/districts", "county", ("county", "on"));
        try
        {
            await organiser.GetAsync("/organiser/districts");
            (await organiser.PostAsync("/organiser/districts", "create",
                    ("new-name", name), ("new-provider", "oneroster"), ("new-district", ""),
                    ("new-address", "https://roster.example.org/ims/oneroster/rostering/v1p2"),
                    ("new-purpose", "Filling in grade and school for young people their families have added, from the district's roster."),
                    ("new-element", "student_id"), ("new-element", "first_name"), ("new-element", "last_name"),
                    ("new-reference", "DPA-" + name), ("new-signed", Day(today.AddDays(-5))), ("new-expires", Day(today.AddYears(1))),
                    ("new-contact-name", "Pat Reyes"), ("new-contact-email", "privacy@kcsd.example.org")))
                .Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=created");
            Guid id = await db.ScalarAsync<Guid>("select id from integration.district_connection where display_name = @n", ("n", name));

            // Without credentials or a guardian's email, it says what's missing and offers no sync.
            await organiser.GetAsync("/organiser/districts");
            string page = Shown(organiser.Html);
            page.ShouldContain("Before it can sync, it needs:");
            page.ShouldContain("the name its credentials are kept under in the vault");
            page.ShouldContain("parent or guardian's email among its fields");
            page.ShouldContain("It hasn't synced yet.");
            organiser.Html.ShouldNotContain($"value=\"sync-{id}\"");

            (await organiser.PostAsync("/organiser/districts", "save-" + id,
                    ($"s{id:N}-name", name), ($"s{id:N}-provider", "oneroster"), ($"s{id:N}-district", ""),
                    ($"s{id:N}-address", "https://roster.example.org/ims/oneroster/rostering/v1p2"), ($"s{id:N}-credential", "kettle.oneroster"),
                    ($"s{id:N}-purpose", "Filling in grade and school for young people their families have added, from the district's roster."),
                    ($"s{id:N}-element", "student_id"), ($"s{id:N}-element", "first_name"), ($"s{id:N}-element", "last_name"), ($"s{id:N}-element", "guardian_email"),
                    ($"s{id:N}-reference", "DPA-" + name), ($"s{id:N}-signed", Day(today.AddDays(-5))), ($"s{id:N}-expires", Day(today.AddYears(1))),
                    ($"s{id:N}-contact-name", "Pat Reyes"), ($"s{id:N}-contact-email", "privacy@kcsd.example.org")))
                .Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=saved");
            (await db.ScalarAsync<string>("select credential_ref from integration.district_connection where id = @id", ("id", id))).ShouldBe("kettle.oneroster");

            using Browser second = db.NewBrowser();
            await second.SignInAsync(SecondOrganiser);
            await second.GetAsync("/organiser/districts");
            await second.PostAsync("/organiser/districts", "on-" + id);
            await second.GetAsync("/organiser/districts");
            second.Html.ShouldContain($"value=\"sync-{id}\"");
            (await second.PostAsync("/organiser/districts", "sync-" + id)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=sync_requested");
            (await db.ScalarAsync<long>(
                    "select count(*) from platform.job where job_type = 'integration.roster_sync' and payload->>'connectionId' = @id and unique_key like '%:now'",
                    ("id", id.ToString())))
                .ShouldBe(1);

            // A run the worker finished, shown as counts, with the field the district sent unasked.
            await db.ScalarAsync<long>(
                """
                with made as (
                insert into integration.roster_sync_run (id, tenant_id, connection_id, started_at, completed_at, state, records_read, records_matched,
                                                         records_unmatched, records_ambiguous, records_inactive, records_applied, records_rejected, fields_dropped)
                select gen_random_uuid(), tenant_id, id, now() - interval '5 minutes', now(), 'succeeded', 1200, 340, 850, 6, 4, 210, 856, array['birthDate']
                  from integration.district_connection where id = @id
                returning 1)
                select count(*) from made
                """, ("id", id));
            await second.GetAsync("/organiser/districts?done=sync_requested");
            page = Shown(second.Html);
            page.ShouldContain("Asked for a sync.");
            page.ShouldContain("1,200 students read: 340 matched, 850 not found, 6 with more than one fit, 4 not active. 210 young people's grade or school updated.");
            page.ShouldContain("dropped: birthDate.");
            second.Html.ShouldNotContain("[districts.");
            second.Html.ShouldNotContain($"value=\"purge-{id}\"");

            // Off, and remembering a student, it offers to remove the district's data (D161).
            (await second.PostAsync("/organiser/districts", "off-" + id)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=disabled");
            await db.ScalarAsync<long>(
                """
                with made as (
                insert into integration.external_identity_map (id, tenant_id, connection_id, entity_kind, external_id_hash, internal_id)
                select gen_random_uuid(), tenant_id, id, 'student', decode(md5(random()::text), 'hex'), gen_random_uuid()
                  from integration.district_connection where id = @id
                returning 1)
                select count(*) from made
                """, ("id", id));
            await second.GetAsync("/organiser/districts");
            Shown(second.Html).ShouldContain("Young people it remembers having matched: 1.");
            second.Html.ShouldContain($"value=\"purge-{id}\"");
            (await second.PostAsync("/organiser/districts", "purge-" + id)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=purge_requested");
            (await db.ScalarAsync<long>(
                    "select count(*) from platform.job where job_type = 'integration.district_purge' and payload->>'connectionId' = @id", ("id", id.ToString())))
                .ShouldBe(1);
        }
        finally
        {
            await organiser.GetAsync("/organiser/districts");
            await organiser.PostAsync("/organiser/districts", "county", ("county", "off"));
        }
    }
}

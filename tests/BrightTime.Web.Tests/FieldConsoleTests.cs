using System.Globalization;
using System.Net;
using BrightTime.Modules.Landscape.Field;
using BrightTime.Seed;
using BrightTime.Seed.Kettle;
using BrightTime.SharedKernel.Ids;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// Field campaigns in the console (D138). The county's organiser begins a campaign, writes its
/// protocol, assigns a young collector to a neighbourhood with themselves as supervisor (an unknown
/// email refused), and makes it active. What the collector's device syncs waits in the review
/// queue; accepting a new place adds it to the inventory, proposed. The supervisor's page shows the
/// assignment and what was recorded. A provider's admin doesn't reach the campaigns.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class FieldConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task An_organiser_runs_a_campaign_and_accepts_what_a_collector_records()
    {
        RequireDatabase();
        string suffix = YouthEnrolment.Letters();
        Guid hood = await db.ScalarAsync<Guid>("select id from platform.neighbourhood where tenant_id = @t and kind = 'neighbourhood' and boundary is not null order by code limit 1",
            ("t", db.Data.TenantId));
        double lat = await db.ScalarAsync<double>("select st_y(st_pointonsurface(boundary::geometry)) from platform.neighbourhood where id = @h", ("h", hood));
        double lon = await db.ScalarAsync<double>("select st_x(st_pointonsurface(boundary::geometry)) from platform.neighbourhood where id = @h", ("h", hood));
        string collectorEmail = $"field-youth-{suffix}@example.org";
        Guid collector = SeedIds.For("user/" + collectorEmail);
        DateOnly month = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-16);
        await db.ScalarAsync<int>(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind, birth_month)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'youth', @m);
            select 1;
            """,
            ("u", collector), ("t", db.Data.TenantId), ("e", collectorEmail), ("m", new DateOnly(month.Year, month.Month, 1)));

        // The organiser begins a campaign, writes its protocol, assigns the collector and makes it active.
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/field")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("field.");
        string name = "Parks survey " + suffix;
        string made = (await organiser.PostAsync("/organiser/field", "create", ("name", name), ("starts", DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))
            .Headers.Location!.PathAndQuery;
        made.ShouldEndWith("?done=created");
        string page = made[..made.IndexOf('?', StringComparison.Ordinal)];
        Guid campaign = Guid.Parse(page[(page.LastIndexOf('/') + 1)..]);

        (await organiser.GetAsync(page)).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("field.");
        (await organiser.PostAsync(page, "save", ("name", name), ("protocol", "Stay with your supervisor."), ("starts", DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ("ends", ""), ("kind", "park"), ("kind", "playground"), ("age", "14")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=saved");
        await organiser.GetAsync(page);
        (await organiser.PostAsync(page, "assign", ("collector", "nobody-" + suffix + "@example.org"), ("hood", hood.ToString()), ("supervisor", Organiser))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(organiser.Html).ShouldContain("No account has that collector's email.");
        (await organiser.PostAsync(page, "assign", ("collector", collectorEmail), ("hood", hood.ToString()), ("supervisor", Organiser)))
            .Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=assigned");
        await organiser.GetAsync(page);
        Shown(organiser.Html).ShouldContain(collectorEmail);
        (await organiser.PostAsync(page, "move-active")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=moved");
        Guid assignment = await db.ScalarAsync<Guid>("select id from landscape.field_assignment where campaign_id = @c", ("c", campaign));

        // The collector's device syncs a new place.
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, collector))
        {
            var synced = await scope.ServiceProvider.GetRequiredService<FieldWork>().SyncAsync(new UserId(collector), "tablet-" + suffix,
                [new ObservationInput(Guid.NewGuid(), assignment, "new_asset", null, "playground", "Swings by the river " + suffix, null, "Two swings.", lat, lon, 6m, DateTimeOffset.UtcNow.AddMinutes(-3))], Ct);
            synced.Value.Single().Status.ShouldBe("created");
        }

        // It waits for review; accepted, the inventory has it, proposed.
        (await organiser.GetAsync("/organiser/field/review")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("field.");
        Shown(organiser.Html).ShouldContain("Swings by the river " + suffix);
        Guid observation = await db.ScalarAsync<Guid>("select id from landscape.field_observation where assignment_id = @a", ("a", assignment));
        (await organiser.PostAsync("/organiser/field/review", "review-" + observation, ("decision", "accept"), ("note", "")))
            .Headers.Location!.PathAndQuery.ShouldBe("/organiser/field/review?done=accept");
        (await db.ScalarAsync<string>("select status || '/' || source from landscape.asset where name = @n", ("n", "Swings by the river " + suffix))).ShouldBe("proposed/field_collection");

        // The supervisor sees the assignment and what was recorded.
        (await organiser.GetAsync("/field/supervising")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("field.");
        string supervising = Shown(organiser.Html);
        supervising.ShouldContain(name);
        supervising.ShouldContain("Two swings.");

        // A provider's admin doesn't reach the campaigns.
        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage refused = await provider.GetAsync("/organiser/field");
        refused.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        refused.Headers.Location!.ToString().ShouldContain("/access-denied");
    }
}

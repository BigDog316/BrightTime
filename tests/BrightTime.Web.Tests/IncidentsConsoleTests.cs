using System.Globalization;
using System.Net;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// The register of security incidents in the console (D165). An organiser opens an incident with
/// a district that has a privacy contact (one without can't be chosen) and drafts the districts'
/// notice; the page doesn't offer them its approval, and a second organiser approves it, which
/// queues the email. A provider's admin can't reach the page.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class IncidentsConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;
    private const string SecondOrganiser = "organiser2@kettle.example.org";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task One_organiser_opens_an_incident_and_drafts_and_another_approves()
    {
        RequireDatabase();
        string title = "Roster export left readable " + Guid.NewGuid().ToString("N")[..8];
        Guid withContact = Guid.NewGuid();
        Guid noContact = Guid.NewGuid();
        await db.ScalarAsync<long>(
            """
            with made as (
            insert into integration.district_connection (id, tenant_id, provider, display_name, privacy_contact_name, privacy_contact_email, created_by, updated_by)
            select x.id, u.tenant_id, x.provider, x.name, x.contact_name, x.contact_email, u.id, u.id
              from identity.app_user u
             cross join (values (@c, 'oneroster', 'Console incident rosters', 'Pat Reyes', 'privacy@kcsd.example.org'),
                                (@n, 'edfi', 'Console incident, no contact', null, null)) as x(id, provider, name, contact_name, contact_email)
             where u.normalized_email = upper(@e)
            returning 1)
            select count(*) from made
            """, ("c", withContact), ("n", noContact), ("e", Organiser));
        Guid incident = Guid.Empty;
        try
        {
            using Browser organiser = db.NewBrowser();
            await organiser.SignInAsync(Organiser);
            (await organiser.GetAsync("/organiser/incidents")).StatusCode.ShouldBe(HttpStatusCode.OK);
            organiser.Html.ShouldNotContain("[incidents.");
            organiser.Html.ShouldContain("href=\"/organiser/incidents\"");
            organiser.Html.ShouldContain($"value=\"{withContact}\"");
            Shown(organiser.Html).ShouldContain("needs a privacy contact first");

            string discovered = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow.AddHours(-6), "America/New_York")
                .ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
            string opened = (await organiser.PostAsync("/organiser/incidents", "open",
                    ("new-title", title),
                    ("new-summary", "A roster export was readable at a guessable address for two days before it was found."),
                    ("new-discovered", discovered), ("new-element", "names"), ("new-element", "school"),
                    ("new-district", withContact.ToString())))
                .Headers.Location!.PathAndQuery;
            opened.ShouldEndWith("?done=opened");
            incident = await db.ScalarAsync<Guid>("select id from integration.security_incident where title = @t", ("t", title));
            opened.ShouldBe($"/organiser/incidents/{incident}?done=opened");

            await organiser.GetAsync(opened);
            string page = Shown(organiser.Html);
            page.ShouldContain("The incident is recorded.");
            page.ShouldContain("Every district is to be told by");
            page.ShouldContain("7 days from discovery");
            page.ShouldContain("Console incident rosters");
            page.ShouldContain("privacy@kcsd.example.org");
            organiser.Html.ShouldNotContain("[incidents.");

            (await organiser.PostAsync($"/organiser/incidents/{incident}", "draft", ("audience", "districts"),
                    ("body", "We found a roster export readable at a guessable address. It held names and schools. It has been removed.")))
                .Headers.Location!.PathAndQuery.ShouldBe($"/organiser/incidents/{incident}?done=drafted");
            Guid notice = await db.ScalarAsync<Guid>("select id from integration.security_incident_notice where incident_id = @i", ("i", incident));
            await organiser.GetAsync($"/organiser/incidents/{incident}");
            Shown(organiser.Html).ShouldContain("You wrote this notice, so someone else has to approve it.");
            organiser.Html.ShouldNotContain($"value=\"approve-{notice}\"");

            using Browser second = db.NewBrowser();
            await second.SignInAsync(SecondOrganiser);
            await second.GetAsync($"/organiser/incidents/{incident}");
            second.Html.ShouldContain($"value=\"approve-{notice}\"");
            (await second.PostAsync($"/organiser/incidents/{incident}", "approve-" + notice)).Headers.Location!.PathAndQuery
                .ShouldBe($"/organiser/incidents/{incident}?done=approved");
            (await db.ScalarAsync<long>(
                    "select count(*) from platform.job where job_type = 'integration.incident_district_mail' and payload->>'noticeId' = @n",
                    ("n", notice.ToString())))
                .ShouldBe(1);

            using Browser provider = db.NewBrowser();
            await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
            HttpResponseMessage denied = await provider.GetAsync("/organiser/incidents");
            denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            denied.Headers.Location!.ToString().ShouldContain("/access-denied");
        }
        finally
        {
            await db.ScalarAsync<long>(
                """
                with gone_jobs as (
                  delete from platform.job where job_type like 'integration.incident%'
                     and (payload->>'incidentId' = @i::text
                          or payload->>'noticeId' in (select id::text from integration.security_incident_notice where incident_id = @i))
                  returning 1),
                gone as (delete from integration.security_incident where id = @i returning 1)
                select (select count(*) from gone_jobs) + (select count(*) from gone)
                """, ("i", incident));
            await db.ScalarAsync<long>("with gone as (delete from integration.district_connection where id in (@c, @n) returning 1) select count(*) from gone",
                ("c", withContact), ("n", noContact));
        }
    }
}

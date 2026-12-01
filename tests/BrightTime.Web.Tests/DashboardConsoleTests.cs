using System.Net;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// The ecosystem dashboard in the console (D144). The county's organiser works it out, then reads
/// it by neighbourhood and by age band, with what was hidden said; a period not on the list falls
/// back to the last 30 days. A provider's admin can't reach it.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class DashboardConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task An_organiser_works_out_the_dashboard_and_reads_it_by_neighbourhood_and_age()
    {
        RequireDatabase();
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/dashboard")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("dashboard.");

        (await organiser.PostAsync("/organiser/dashboard", "refresh")).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/dashboard?days=30&by=neighbourhood&done=refreshed");
        await organiser.GetAsync("/organiser/dashboard?days=30&by=neighbourhood&done=refreshed");
        string page = Shown(organiser.Html);
        page.ShouldContain("The dashboard has been worked out again.");
        page.ShouldContain("Young people served");
        page.ShouldContain("Figures hidden:");
        page.ShouldContain("Worked out ");

        (await organiser.GetAsync("/organiser/dashboard?days=90&by=age_band")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("dashboard.");
        string byAge = Shown(organiser.Html);
        byAge.ShouldMatch("value=\"age_band\" selected");
        byAge.ShouldMatch("value=\"90\" selected");

        // Not a period on the list: the last 30 days.
        await organiser.GetAsync("/organiser/dashboard?days=7");
        Shown(organiser.Html).ShouldMatch("value=\"30\" selected");

        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage denied = await provider.GetAsync("/organiser/dashboard");
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/access-denied");
    }

    [Fact]
    public async Task A_civic_viewer_reads_the_dashboards_without_their_buttons_and_an_organiser_picks_an_organisation()
    {
        RequireDatabase();
        string email = $"civic-{YouthEnrolment.Letters()}@example.org";
        await db.ScalarAsync<int>(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'civic_viewer';
            select 1;
            """,
            ("u", BrightTime.Seed.SeedIds.For("user/" + email)), ("t", db.Data.TenantId), ("e", email));

        using Browser civic = db.NewBrowser();
        await civic.SignInAsync(email);
        foreach (string path in new[] { "/organiser/dashboard", "/organiser/supply", "/organiser/deserts" })
        {
            (await civic.GetAsync(path)).StatusCode.ShouldBe(HttpStatusCode.OK, path);
            civic.Html.ShouldNotContain("Work it out now");
        }

        civic.Html.ShouldContain("/organiser/dashboard");
        HttpResponseMessage census = await civic.GetAsync("/organiser/census");
        census.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        census.Headers.Location!.ToString().ShouldContain("/access-denied");

        // The county's organiser works it out, then picks an organisation: its listings, by name.
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        await organiser.GetAsync("/organiser/dashboard");
        await organiser.PostAsync("/organiser/dashboard", "refresh");
        Guid org = db.Data.Organisations.Where(o => o.Status == "approved").OrderBy(o => o.Id).First().Id;
        (await organiser.GetAsync($"/organiser/dashboard?org={org}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        string picked = Shown(organiser.Html);
        picked.ShouldMatch($"value=\"{org}\" selected");
        picked.ShouldMatch("value=\"listing\" selected");
        picked.ShouldContain("Work it out now");
    }

    [Fact]
    public async Task A_providers_admin_reads_their_own_dashboard_and_not_another_organisations()
    {
        RequireDatabase();
        var orgs = db.Data.Organisations.Where(o => o.Status == "approved").OrderBy(o => o.Id).Take(2).ToList();
        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{orgs[0].Slug}.example.org");

        (await provider.GetAsync($"/provider/orgs/{orgs[0].Id}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        provider.Html.ShouldContain($"/provider/orgs/{orgs[0].Id}/dashboard");

        (await provider.GetAsync($"/provider/orgs/{orgs[0].Id}/dashboard")).StatusCode.ShouldBe(HttpStatusCode.OK);
        // A missing key shows as [key]; the intro's own words end in "dashboard.".
        provider.Html.ShouldNotContain("[dashboard.");
        provider.Html.ShouldNotContain("[provider.dashboard.");
        string page = Shown(provider.Html);
        page.ShouldContain("Young people served");
        page.ShouldContain("Figures hidden:");
        page.ShouldMatch("value=\"listing\" selected");

        await provider.GetAsync($"/provider/orgs/{orgs[0].Id}/dashboard?by=age_band&days=365");
        Shown(provider.Html).ShouldMatch("value=\"age_band\" selected");

        await provider.GetAsync($"/provider/orgs/{orgs[1].Id}/dashboard");
        Shown(provider.Html).ShouldContain("Only this organisation's staff can see its dashboard.");
    }
}

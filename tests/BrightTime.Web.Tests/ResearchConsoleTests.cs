using System.Net;
using BrightTime.Seed;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// Research exports in the console (D146). A researcher asks for an extract (a purpose too short
/// refused first); the county's organiser approves it with a data-use agreement; the researcher
/// sees it ready and downloads the zip; the organiser withdraws it. A provider's admin reaches
/// neither page.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class ResearchConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task A_researcher_asks_an_organiser_approves_and_the_researcher_downloads()
    {
        RequireDatabase();
        string email = $"researcher-{YouthEnrolment.Letters()}@example.org";
        Guid researcherId = SeedIds.For("user/" + email);
        await db.ScalarAsync<int>(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'researcher';
            select 1;
            """,
            ("u", researcherId), ("t", db.Data.TenantId), ("e", email));
        string purpose = "To learn which neighbourhoods' young people come back to programs, for the county's annual review " + email;

        using Browser researcher = db.NewBrowser();
        await researcher.SignInAsync(email);
        (await researcher.GetAsync("/research")).StatusCode.ShouldBe(HttpStatusCode.OK);
        researcher.Html.ShouldNotContain("[research.");
        // Ending yesterday: UTC's today can already be tomorrow in the county, which the request refuses.
        string today = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        string yearAgo = DateTime.UtcNow.AddDays(-365).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        (await researcher.PostAsync("/research", "ask", ("purpose", "Too short."), ("from", yearAgo), ("to", today), ("k", "10"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(researcher.Html).ShouldContain("Say what the data is for in a sentence or more");
        await researcher.GetAsync("/research");
        (await researcher.PostAsync("/research", "ask", ("purpose", purpose), ("from", yearAgo), ("to", today), ("k", "10"))).Headers.Location!.PathAndQuery
            .ShouldBe("/research?done=requested");
        Guid export = await db.ScalarAsync<Guid>("select id from analytics.research_export where requested_by = @u", ("u", researcherId));

        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/research")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("[research.");
        string waiting = Shown(organiser.Html);
        waiting.ShouldContain(purpose);
        waiting.ShouldContain($"Asked for by {email}");
        (await organiser.PostAsync("/organiser/research", "approve-" + export, ("dua", "DUA-CONSOLE-1"))).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/research?done=approved");

        await researcher.GetAsync("/research");
        Shown(researcher.Html).ShouldContain("Ready to download");
        HttpResponseMessage file = await researcher.GetAsync($"/research/exports/{export}/download");
        file.StatusCode.ShouldBe(HttpStatusCode.OK);
        file.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");

        await organiser.GetAsync("/organiser/research");
        (await organiser.PostAsync("/organiser/research", "revoke-" + export)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/research?done=revoked");
        HttpResponseMessage gone = await researcher.GetAsync($"/research/exports/{export}/download");
        gone.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        gone.Headers.Location!.ToString().ShouldContain("problem=research.unavailable");

        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        foreach (string path in new[] { "/research", "/organiser/research" })
        {
            HttpResponseMessage denied = await provider.GetAsync(path);
            denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            denied.Headers.Location!.ToString().ShouldContain("/access-denied");
        }
    }
}

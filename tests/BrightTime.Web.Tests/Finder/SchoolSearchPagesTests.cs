using System.Net;
using System.Text.RegularExpressions;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests.Finder;

/// <summary>
/// "Near a school" on <c>/search</c> (D184): the county's own schools, one place at a time, and a
/// feed that lists what the page lists.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed partial class SchoolSearchPagesTests(ConsoleFixture db)
{
    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private async Task<string> PageAsync(string path)
    {
        using Browser browser = db.NewBrowser();
        HttpResponseMessage response = await browser.GetAsync(path);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, path);
        return browser.Html;
    }

    /// <summary>A school of the test's own, standing at a searchable listing's place.</summary>
    private async Task<(Guid Id, string Name)> SchoolAsync()
    {
        Guid id = Guid.CreateVersion7();
        string name = "Finder School " + id.ToString("N")[..12];
        await db.ScalarAsync<Guid>(
            """
            insert into platform.school (id, tenant_id, name, location)
            select @id, @t, @name, (select location from opportunity.listing_search where location is not null order by listing_id limit 1)
            returning id
            """, ("id", id), ("t", KettleSeed.TenantId), ("name", name));
        return (id, name);
    }

    [Fact]
    public async Task A_school_narrows_the_results_and_its_feed_lists_the_same_place()
    {
        RequireDatabase();
        (Guid school, string name) = await SchoolAsync();

        string html = await PageAsync($"/search?nearSchool={school}&radiusM=3219&sort=nearest");

        html.ShouldContain($"within 2 mi of {name}");
        html.ShouldContain("<option value=\"805\">Within 0.5 mi</option>");
        html.ShouldContain("<li>0 ft away</li>"); // the school stands at the first listing's place
        html.ShouldContain($"<option value=\"{school}\" selected");
        html.ShouldContain("class=\"listing\"");
        html.ShouldNotContain("aria-invalid=\"true\"");

        string feed = WebUtility.HtmlDecode(Href().Matches(html).Select(m => m.Groups[1].Value)
            .First(h => h.Contains("calendar.ics", StringComparison.Ordinal)));
        feed.ShouldContain($"nearSchool={school}");
        feed.ShouldContain("radiusM=3219");
        feed.ShouldNotContain("sort=");

        using Browser browser = db.NewBrowser();
        HttpResponseMessage ics = await browser.GetAsync(new Uri(feed).PathAndQuery);
        ics.StatusCode.ShouldBe(HttpStatusCode.OK);
        ics.Content.Headers.ContentType!.MediaType.ShouldBe("text/calendar");
    }

    [Fact]
    public async Task A_school_with_a_neighbourhood_or_an_address_is_one_place_too_many()
    {
        RequireDatabase();
        (Guid school, _) = await SchoolAsync();

        string withHood = await PageAsync($"/search?nearSchool={school}&hood=hood-downtown");
        withHood.ShouldContain("Choose one place: a neighbourhood, a school or an address.");
        withHood.ShouldContain("aria-invalid=\"true\" aria-describedby=\"err-nearSchool\"");
        withHood.ShouldNotContain("class=\"listing\"");

        string withAddress = await PageAsync($"/search?nearSchool={school}&nearAddress=1%20Main%20Street");
        withAddress.ShouldContain("Choose one place: a neighbourhood, a school or an address.");
        withAddress.ShouldContain("err-nearAddress");
    }

    [Fact]
    public async Task An_unknown_school_is_ignored_and_said_so_and_a_feed_wont_take_a_radius_without_one()
    {
        RequireDatabase();

        string html = await PageAsync($"/search?nearSchool={Guid.CreateVersion7()}&radiusM=2000");
        html.ShouldContain("We don&#x27;t know that school, so it was ignored.");
        html.ShouldContain("class=\"listing\"");

        using Browser browser = db.NewBrowser();
        (await browser.GetAsync("/search/calendar.ics?radiusM=2000")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await browser.GetAsync("/search/calendar.ics?nearSchool=" + Guid.CreateVersion7() + "&radiusM=far")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [GeneratedRegex("href=\"([^\"]+)\"")]
    private static partial Regex Href();
}

using System.Net;
using System.Text.RegularExpressions;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// The map widget (D152). The county's organiser makes maps of a search and of a collection; each
/// shows the neighbourhoods with how many listings each has under the widget's presets, and its
/// areas stay in the frame. Choosing one lists that area's listings below the map, as many as its
/// count says, with a link to the same on the county's site. An unknown area is just the map.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed partial class MapWidgetWebTests(ConsoleFixture db)
{
    private const string Site = "https://library.example.org";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    /// <summary>The first area in the list under the map, which is the one with the most listings.</summary>
    [GeneratedRegex("""class="hood-list">\s*<li><a href="(/embed/[^"#]+)#embed-results" target="_self">""")]
    private static partial Regex Busiest();

    [GeneratedRegex("""id="embed-results">[^<]*?(\d+) activit""")]
    private static partial Regex Count();

    [GeneratedRegex("""<li class="listing">""")]
    private static partial Regex Card();

    private async Task<string> MakeAsync(Browser organiser, Guid client, string label, params (string, string)[] fields)
    {
        await organiser.GetAsync("/organiser/widgets");
        (await organiser.PostAsync("/organiser/widgets", "create",
            [("new-client", client.ToString()), ("new-label", label), ("new-kind", "map"), ("new-origins", Site), .. fields]))
            .Headers.Location!.PathAndQuery.ShouldBe("/organiser/widgets?done=created");
        return await db.ScalarAsync<string>("select widget_key from integration.widget_config where label = @l", ("l", label));
    }

    /// <summary>Opens a map widget, checks the map, and follows its busiest area; returns that area's page.</summary>
    private static async Task<string> BusiestAreaAsync(Browser visitor, string key)
    {
        (await visitor.GetAsync($"/embed/{key}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        string map = Shown(visitor.Html);
        map.ShouldNotContain("[widget.");
        map.ShouldNotContain("[map.");
        map.ShouldNotContain("[finder.");
        map.ShouldContain("class=\"hood-map");
        map.ShouldContain($"href=\"/embed/{key}?hood=");
        map.ShouldNotContain("id=\"embed-results\"");

        Match busiest = Busiest().Match(map);
        busiest.Success.ShouldBeTrue("the map lists its areas, the busiest first, linking within the frame");
        (await visitor.GetAsync(busiest.Groups[1].Value)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string area = Shown(visitor.Html);
        area.ShouldContain("aria-current=\"location\"");

        int count = int.Parse(Count().Match(area).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        count.ShouldBeGreaterThan(0);
        int cards = Card().Count(area);
        if (area.Contains("rel=\"next\"", StringComparison.Ordinal))
        {
            cards.ShouldBe(24, "a full first page");
        }
        else
        {
            cards.ShouldBe(count, "the area lists what its count says");
        }

        return area;
    }

    [Fact]
    public async Task A_map_widget_counts_each_neighbourhood_and_lists_the_one_chosen_in_its_frame()
    {
        RequireDatabase();
        string suffix = Guid.NewGuid().ToString("N")[..8];
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(KettleAccounts.OrganiserEmail);
        await organiser.GetAsync("/organiser/api-clients");
        await organiser.PostAsync("/organiser/api-clients", "create", ("new-name", "Maps " + suffix), ("new-scope", "listings.read"), ("new-rate", "60"));
        Guid client = await db.ScalarAsync<Guid>("select id from platform.api_client where name = @n", ("n", "Maps " + suffix));
        string collection = await db.ScalarAsync<string>("""
            select c.slug::text from opportunity.collection c
             where c.status = 'published' and exists (select 1 from opportunity.collection_item i where i.collection_id = c.id)
             order by c.slug limit 1
            """);

        await organiser.GetAsync("/organiser/widgets");
        organiser.Html.ShouldContain("value=\"map\"");
        string ofSearch = await MakeAsync(organiser, client, "Programs near you " + suffix, ("new-listing-kind", "program"));
        string ofCollection = await MakeAsync(organiser, client, "Our picks near you " + suffix, ("new-collection", collection));
        (await db.ScalarAsync<string>("select preset_filters::text from integration.widget_config where widget_key = @k", ("k", ofCollection))).ShouldContain(collection);

        using Browser visitor = db.NewBrowser();
        string programs = await BusiestAreaAsync(visitor, ofSearch);
        programs.ShouldContain("href=\"/search?");
        programs.ShouldContain("kind=program");
        programs.ShouldMatch("href=\"/search\\?[^\"]*hood=");

        string picks = await BusiestAreaAsync(visitor, ofCollection);
        picks.ShouldContain($"href=\"/collections/{collection}\"");

        (await visitor.GetAsync($"/embed/{ofSearch}?hood=nowhere")).StatusCode.ShouldBe(HttpStatusCode.OK);
        visitor.Html.ShouldContain("class=\"hood-map");
        visitor.Html.ShouldNotContain("id=\"embed-results\"");
    }
}

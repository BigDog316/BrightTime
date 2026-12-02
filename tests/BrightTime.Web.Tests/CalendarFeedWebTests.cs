using System.Net;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// Calendar feeds on the website (D151). A search offers to subscribe to its own filters (webcal,
/// and the address to copy), and its feed holds those sessions; so does a collection. The county's
/// organiser makes calendar widgets, of a collection and of a search: each shows the coming sessions
/// day by day and offers its own feed, which only a calendar widget has.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class CalendarFeedWebTests(ConsoleFixture db)
{
    private const string Site = "https://library.example.org";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    private static async Task<string> IcsAsync(Browser browser, string path)
    {
        HttpResponseMessage response = await browser.GetAsync(path);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, path);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/calendar");
        response.Headers.CacheControl!.MaxAge.ShouldBe(TimeSpan.FromMinutes(15));
        browser.Html.ShouldStartWith("BEGIN:VCALENDAR");
        return browser.Html.Replace("\r\n ", "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_and_a_collection_offer_their_own_feeds()
    {
        RequireDatabase();
        using Browser visitor = db.NewBrowser();
        (await visitor.GetAsync("/search?kind=program")).StatusCode.ShouldBe(HttpStatusCode.OK);
        string page = Shown(visitor.Html);
        page.ShouldNotContain("[feed.");
        page.ShouldContain($"href=\"webcal://{ConsoleFixture.Host}/search/calendar.ics?kind=program\"");
        page.ShouldContain($"value=\"{ConsoleFixture.PublicBaseUrl}search/calendar.ics?kind=program\"");

        string search = await IcsAsync(visitor, "/search/calendar.ics?kind=program");
        search.ShouldContain("X-WR-CALNAME:");
        search.ShouldContain("BEGIN:VEVENT");
        search.ShouldContain($"URL:{ConsoleFixture.PublicBaseUrl}listings/");
        (await visitor.GetAsync("/search/calendar.ics?age=old")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        string slug = await db.ScalarAsync<string>("select slug::text from opportunity.collection where status = 'published' order by slug limit 1");
        await visitor.GetAsync($"/collections/{slug}");
        Shown(visitor.Html).ShouldContain($"href=\"webcal://{ConsoleFixture.Host}/collections/{slug}/calendar.ics\"");
        (await IcsAsync(visitor, $"/collections/{slug}/calendar.ics")).ShouldContain("X-WR-CALNAME:");
        (await visitor.GetAsync("/collections/no-such-collection/calendar.ics")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Calendar_widgets_show_the_coming_sessions_day_by_day_with_their_own_feed()
    {
        RequireDatabase();
        string suffix = Guid.NewGuid().ToString("N")[..8];
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(KettleAccounts.OrganiserEmail);
        await organiser.GetAsync("/organiser/api-clients");
        await organiser.PostAsync("/organiser/api-clients", "create", ("new-name", "Calendars " + suffix), ("new-scope", "ical.read"), ("new-rate", "60"));
        Guid client = await db.ScalarAsync<Guid>("select id from platform.api_client where name = @n", ("n", "Calendars " + suffix));
        string collection = await db.ScalarAsync<string>("""
            select c.slug::text from opportunity.collection c
             where c.status = 'published'
               and exists (select 1 from opportunity.collection_item i join opportunity.listing_occurrence o on o.listing_id = i.listing_id
                            where i.collection_id = c.id and not o.is_cancelled and o.starts_at between now() and now() + interval '28 days')
             order by c.slug limit 1
            """);

        await organiser.GetAsync("/organiser/widgets");
        organiser.Html.ShouldContain("value=\"calendar\"");
        (await organiser.PostAsync("/organiser/widgets", "create",
            ("new-client", client.ToString()), ("new-label", "This month " + suffix), ("new-kind", "calendar"), ("new-collection", collection), ("new-origins", Site)))
            .Headers.Location!.PathAndQuery.ShouldBe("/organiser/widgets?done=created");
        await organiser.GetAsync("/organiser/widgets");
        (await organiser.PostAsync("/organiser/widgets", "create",
            ("new-client", client.ToString()), ("new-label", "Free this month " + suffix), ("new-kind", "calendar"), ("new-free", "1"), ("new-origins", Site)))
            .Headers.Location!.PathAndQuery.ShouldBe("/organiser/widgets?done=created");
        string ofCollection = await db.ScalarAsync<string>("select widget_key from integration.widget_config where label = @l", ("l", "This month " + suffix));
        string ofSearch = await db.ScalarAsync<string>("select widget_key from integration.widget_config where label = @l", ("l", "Free this month " + suffix));
        (await db.ScalarAsync<string>("select preset_filters::text from integration.widget_config where widget_key = @k", ("k", ofCollection))).ShouldContain(collection);

        using Browser visitor = db.NewBrowser();
        foreach ((string key, string label) in new[] { (ofCollection, "This month " + suffix), (ofSearch, "Free this month " + suffix) })
        {
            (await visitor.GetAsync($"/embed/{key}")).StatusCode.ShouldBe(HttpStatusCode.OK);
            string embed = Shown(visitor.Html);
            embed.ShouldNotContain("[widget.");
            embed.ShouldNotContain("[feed.");
            embed.ShouldContain("class=\"embed-day\"");
            embed.ShouldContain("href=\"/listings/");
            embed.ShouldContain($"href=\"webcal://{ConsoleFixture.Host}/embed/{key}/calendar.ics\"");
            (await IcsAsync(visitor, $"/embed/{key}/calendar.ics")).ShouldContain("X-WR-CALNAME:" + label);
        }

        string searchWidget = await db.ScalarAsync<string>("select widget_key from integration.widget_config where widget_kind = 'search' and is_enabled order by created_at limit 1");
        (await visitor.GetAsync($"/embed/{searchWidget}/calendar.ics")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await visitor.GetAsync("/embed/w000000000000/calendar.ics")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}

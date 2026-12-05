using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using BrightTime.Abstractions.Geocoding;

namespace BrightTime.Web.Tests.Finder;

/// <summary>
/// "Near an address" on <c>/search</c> (D8, D183): geocoded for the request, inside the county,
/// carried by the page's own links and never by its calendar feed.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed partial class AddressSearchPagesTests(ConsoleFixture db)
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

    private async Task<string> AnsweredAddressAsync(GeocodeAccuracy accuracy = GeocodeAccuracy.Parcel)
    {
        string point = await db.ScalarAsync<string>(
            "select st_y(location::geometry)::text || ' ' || st_x(location::geometry)::text from opportunity.listing_search where location is not null order by listing_id limit 1");
        string[] parts = point.Split(' ');
        string address = $"{System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, 999)} Finder Lane {Guid.NewGuid():N}"[..30];
        db.Geocoder.Answer(address, double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture), accuracy);
        return address;
    }

    [Fact]
    public async Task An_address_in_the_county_narrows_the_results_and_stays_out_of_the_feed()
    {
        RequireDatabase();
        string address = await AnsweredAddressAsync();

        string html = await PageAsync($"/search?nearAddress={Uri.EscapeDataString(address)}&radiusM=3219&sort=nearest");

        html.ShouldContain("within 2 mi of the address");
        html.ShouldContain($"value=\"{address}\"");
        html.ShouldContain("<option value=\"3219\" selected");
        html.ShouldContain("class=\"listing\"");
        html.ShouldNotContain("aria-invalid=\"true\"");

        string[] feeds = [.. Href().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).Where(h => h.Contains("calendar.ics", StringComparison.Ordinal))];
        feeds.ShouldNotBeEmpty();
        feeds.ShouldAllBe(h => !h.Contains("nearAddress", StringComparison.Ordinal) && !h.Contains("radiusM", StringComparison.Ordinal));
        string list = WebUtility.HtmlDecode(Href().Matches(html).Select(m => m.Groups[1].Value).First(h => h.Contains("view=map", StringComparison.Ordinal)));
        list.ShouldContain("nearAddress=");
    }

    [Fact]
    public async Task An_address_not_found_or_found_only_as_a_town_is_a_field_error()
    {
        RequireDatabase();
        string town = await AnsweredAddressAsync(GeocodeAccuracy.Locality);

        foreach (string address in new[] { "1 Nowhere At All", town })
        {
            string html = await PageAsync($"/search?nearAddress={Uri.EscapeDataString(address)}");

            html.ShouldContain("We couldn&#x27;t find that address in the county.");
            html.ShouldContain("aria-invalid=\"true\" aria-describedby=\"nearAddress-hint err-nearAddress\"");
            html.ShouldNotContain("class=\"listing\"");
        }
    }

    [Fact]
    public async Task An_address_in_two_places_lists_them_as_links_and_the_one_followed_is_searched_from()
    {
        RequireDatabase();
        string point = await db.ScalarAsync<string>(
            "select st_y(location::geometry)::text || ' ' || st_x(location::geometry)::text from opportunity.listing_search where location is not null order by listing_id limit 1");
        string[] parts = point.Split(' ');
        (double lat, double lon) = (double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture));
        string address = $"{System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, 999)} Choice Lane {Guid.NewGuid():N}"[..30];
        db.Geocoder.AnswerPlaces(address, ("Choice Lane, Eastfield", lat + 0.05, lon), ("Choice Lane, Millbrook", lat, lon));

        string asked = await PageAsync($"/search?nearAddress={Uri.EscapeDataString(address)}&radiusM=3219&sort=nearest");

        asked.ShouldContain("That address is in more than one place in the county. Which one do you mean?");
        asked.ShouldContain("aria-invalid=\"true\" aria-describedby=\"nearAddress-hint err-nearAddress\"");
        asked.ShouldNotContain("class=\"listing\"");
        string[] choices = [.. Href().Matches(asked).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).Where(h => h.Contains("addressChoice=", StringComparison.Ordinal))];
        choices.Length.ShouldBe(2);
        string millbrook = choices.Single(h => h.Contains("Millbrook", StringComparison.Ordinal));
        millbrook.ShouldContain("radiusM=3219");
        millbrook.ShouldContain("nearAddress=");

        string chosen = await PageAsync(millbrook);

        chosen.ShouldContain("class=\"listing\"");
        chosen.ShouldContain("Searching near Choice Lane, Millbrook.");
        chosen.ShouldContain("name=\"addressChoice\" value=\"Choice Lane, Millbrook\"");
        chosen.ShouldNotContain("aria-invalid=\"true\"");
        string[] feeds = [.. Href().Matches(chosen).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).Where(h => h.Contains("calendar.ics", StringComparison.Ordinal))];
        feeds.ShouldAllBe(h => !h.Contains("addressChoice", StringComparison.Ordinal));
        string map = WebUtility.HtmlDecode(Href().Matches(chosen).Select(m => m.Groups[1].Value).First(h => h.Contains("view=map", StringComparison.Ordinal)));
        map.ShouldContain("addressChoice=");
    }

    [Fact]
    public async Task An_address_with_a_neighbourhood_or_a_wrong_radius_is_refused()
    {
        RequireDatabase();
        string address = await AnsweredAddressAsync();

        string both = await PageAsync($"/search?nearAddress={Uri.EscapeDataString(address)}&hood=hood-downtown");
        both.ShouldContain("Choose one place: a neighbourhood, a school or an address.");

        string radius = await PageAsync($"/search?nearAddress={Uri.EscapeDataString(address)}&radiusM=far");
        radius.ShouldContain("Choose one of the distances.");
    }

    [Fact]
    public async Task A_geocoder_that_cant_answer_shows_every_result_and_says_why()
    {
        RequireDatabase();
        db.Geocoder.Down = true;
        try
        {
            string html = await PageAsync("/search?nearAddress=1%20Main%20Street&radiusM=1000");

            html.ShouldContain("Searching near an address isn&#x27;t working right now");
            html.ShouldContain("class=\"listing\"");
            html.ShouldNotContain("of the address");
        }
        finally
        {
            db.Geocoder.Down = false;
        }
    }

    [GeneratedRegex("href=\"([^\"]+)\"")]
    private static partial Regex Href();
}

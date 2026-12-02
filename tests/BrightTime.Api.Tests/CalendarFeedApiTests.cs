using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BrightTime.Api.Public;

namespace BrightTime.Api.Tests;

/// <summary>
/// Calendar feeds from the API (D151). Anyone subscribes to what a search finds: one event per
/// session in the next 90 days, its UID the listing file's, at most 1,000, named, asking to be
/// refreshed hourly and kept a quarter hour, with an ETag that answers 304 when nothing changed. A
/// private site is its name and neighbourhood only; a cancelled session drops out. A collection has
/// its own feed. A malformed filter is refused, an unknown collection is a 404, and a partner's key
/// needs <c>ical.read</c>.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed partial class CalendarFeedApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    [GeneratedRegex(@"^DTSTART:(\d{8}T\d{6}Z)\r?$", RegexOptions.Multiline)]
    private static partial Regex Start();

    [GeneratedRegex(@"^UID:(\S+)\r?$", RegexOptions.Multiline)]
    private static partial Regex Uid();

    private async Task<HttpResponseMessage> GetAsync(string path, string? key = null, string? etag = null)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri("api/v1/public/" + path, UriKind.Relative));
        if (key is not null)
        {
            request.Headers.Add(ApiKeyMiddleware.Header, key);
        }

        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using HttpClient client = api.Client();
        return await client.SendAsync(request, Ct);
    }

    private static async Task<string> IcsAsync(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/calendar");
        body.ShouldStartWith("BEGIN:VCALENDAR");
        return body;
    }

    private static string Unfolded(string ics) => ics.Replace("\r\n ", "", StringComparison.Ordinal).Replace("\n ", "", StringComparison.Ordinal);

    private static string Uid(Guid listing, DateTimeOffset start) =>
        string.Create(CultureInfo.InvariantCulture, $"{listing:N}-{start.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}@brighttime");

    [Fact]
    public async Task A_search_feed_holds_the_next_90_days_sessions_kept_a_quarter_hour_with_an_etag()
    {
        RequireDatabase();
        HttpResponseMessage response = await GetAsync("listings.ics");
        string ics = Unfolded(await IcsAsync(response));
        response.Headers.CacheControl!.Public.ShouldBeTrue();
        response.Headers.CacheControl.MaxAge.ShouldBe(TimeSpan.FromMinutes(15));
        string etag = response.Headers.ETag!.Tag;

        ics.ShouldContain("X-WR-CALNAME:");
        ics.ShouldContain("REFRESH-INTERVAL;VALUE=DURATION:PT1H");
        DateTime[] starts = [.. Start().Matches(ics).Select(m => DateTime.ParseExact(m.Groups[1].Value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal))];
        starts.Length.ShouldBe(1000, "the seed has more sessions in 90 days than a feed holds");
        starts.ShouldBeInOrder();
        starts.First().ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-1));
        starts.Last().ShouldBeLessThan(DateTime.UtcNow.AddDays(90));
        Uid().Matches(ics).Select(m => m.Groups[1].Value).Distinct().Count().ShouldBe(1000);

        (await GetAsync("listings.ics", etag: etag)).StatusCode.ShouldBe(HttpStatusCode.NotModified);

        (await GetAsync("listings.ics?age=old")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_private_site_is_its_name_only_and_a_cancelled_session_drops_out()
    {
        RequireDatabase();
        Guid listing = await api.ScalarAsync<Guid>("""
            select l.id from opportunity.listing_occurrence o
              join opportunity.listing l on l.id = o.listing_id
              join directory.site s on s.id = o.site_id
             where l.status = 'published' and not o.is_cancelled and not s.is_address_public and s.address_line1 is not null
               and o.starts_at between now() + interval '1 day' and now() + interval '60 days'
             order by l.id limit 1
            """);
        Guid org = await api.ScalarAsync<Guid>("select org_id from opportunity.listing where id = @l", ("l", listing));
        string address = await api.ScalarAsync<string>("""
            select s.address_line1 from opportunity.listing_occurrence o join directory.site s on s.id = o.site_id
             where o.listing_id = @l and not s.is_address_public limit 1
            """, ("l", listing));
        string site = await api.ScalarAsync<string>("""
            select s.name from opportunity.listing_occurrence o join directory.site s on s.id = o.site_id
             where o.listing_id = @l and not s.is_address_public limit 1
            """, ("l", listing));
        (long id, DateTimeOffset start) = (
            await api.ScalarAsync<long>("select id from opportunity.listing_occurrence where listing_id = @l and not is_cancelled and starts_at > now() + interval '1 day' order by starts_at limit 1", ("l", listing)),
            new DateTimeOffset(await api.ScalarAsync<DateTime>("select starts_at from opportunity.listing_occurrence where listing_id = @l and not is_cancelled and starts_at > now() + interval '1 day' order by starts_at limit 1", ("l", listing)), TimeSpan.Zero));

        string ics = Unfolded(await IcsAsync(await GetAsync($"listings.ics?orgId={org}")));
        ics.ShouldContain("UID:" + Uid(listing, start));
        ics.ShouldContain(site.Replace(",", "\\,", StringComparison.Ordinal));
        ics.ShouldNotContain(address.Replace(",", "\\,", StringComparison.Ordinal));

        await api.ExecuteAsync("update opportunity.listing_occurrence set is_cancelled = true where id = @id", ("id", id));
        try
        {
            Unfolded(await IcsAsync(await GetAsync($"listings.ics?orgId={org}"))).ShouldNotContain("UID:" + Uid(listing, start));
        }
        finally
        {
            await api.ExecuteAsync("update opportunity.listing_occurrence set is_cancelled = false where id = @id", ("id", id));
        }
    }

    [Fact]
    public async Task A_collection_has_its_own_feed_and_a_key_needs_the_calendar_scope()
    {
        RequireDatabase();
        (string slug, string title) = (
            await api.ScalarAsync<string>("select slug::text from opportunity.collection where status = 'published' order by slug limit 1"),
            await api.ScalarAsync<string>("select title from opportunity.collection where status = 'published' order by slug limit 1"));
        string ics = Unfolded(await IcsAsync(await GetAsync($"collections/{slug}/calendar.ics")));
        ics.ShouldContain("X-WR-CALNAME:" + title.Replace(",", "\\,", StringComparison.Ordinal));
        (await GetAsync("collections/no-such-collection/calendar.ics")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        string password = await api.SetPasswordAsync(Organiser);
        HttpClient organiser = ApiFixture.WithBearer(api.Client(), (await api.SignInAsync(Organiser, password)).AccessToken);
        async Task<string> KeyAsync(params string[] scopes)
        {
            HttpResponseMessage made = await organiser.PostAsJsonAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative),
                new { name = "Feeds " + ApiFixture.Letters(), scopes, ratePerMinute = 60 }, Ct);
            made.StatusCode.ShouldBe(HttpStatusCode.Created);
            return (await made.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("key").GetString()!;
        }

        string listingsOnly = await KeyAsync("listings.read");
        HttpResponseMessage refused = await GetAsync("listings.ics", listingsOnly);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:api_client.scope");
        await IcsAsync(await GetAsync($"collections/{slug}/calendar.ics", await KeyAsync("ical.read")));
    }
}

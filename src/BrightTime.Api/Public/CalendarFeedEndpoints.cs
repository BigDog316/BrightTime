using BrightTime.Hosting.Calendars;
using BrightTime.Hosting.Tenancy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Localisation;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Details;
using BrightTime.Modules.Opportunities.Search;
using BrightTime.Modules.Platform.Clients;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Time;

namespace BrightTime.Api.Public;

/// <summary>
/// Calendar feeds (D151): the next 90 days' sessions of what a search finds
/// (<c>/public/listings.ics</c>, the search's own filters) or of a collection, for a calendar app to
/// subscribe to. Anonymous, or with a key that may read <c>ical.read</c>. Kept a quarter hour, with an
/// ETag; outside <c>/public</c>'s one-minute cache.
/// </summary>
public static class CalendarFeedEndpoints
{
    public static RouteGroupBuilder MapCalendarFeedEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        RouteGroupBuilder feeds = api.MapGroup("/public").AllowAnonymous().RequireRateLimiting(PublicEndpoints.RateLimit);
        feeds.MapGet("/listings.ics", SearchAsync).RequireApiScope(ApiScopes.Calendar)
            .Produces(StatusCodes.Status200OK, contentType: "text/calendar").Produces(StatusCodes.Status304NotModified);
        feeds.MapGet("/collections/{slug}/calendar.ics", CollectionAsync).RequireApiScope(ApiScopes.Calendar)
            .Produces(StatusCodes.Status200OK, contentType: "text/calendar").Produces(StatusCodes.Status304NotModified);
        return api;
    }

    private static async Task<IResult> SearchAsync(
        HttpContext http, ITenantContext tenant, SiteContext site, IGeographyQueries geography, ISessionFeeds feeds, Text text, IClock clock, CancellationToken ct)
    {
        Dictionary<string, string[]> values = http.Request.Query.ToDictionary(q => q.Key, q => q.Value.Where(v => v is not null).Select(v => v!).ToArray(), StringComparer.Ordinal);
        IReadOnlyList<NeighbourhoodShape> hoods = values.ContainsKey("nearNeighbourhood")
            ? await geography.GetNeighbourhoodsAsync(tenant.Locale.Code, ct).ConfigureAwait(false)
            : [];
        PublicSearchParse parsed = PublicSearchRequest.Parse(
            values, tenant.TenantId.Value, tenant.Locale,
            code => hoods.FirstOrDefault(h => string.Equals(h.Code, code, StringComparison.OrdinalIgnoreCase))?.Id);
        if (parsed.Query is null)
        {
            return ApiProblems.Validation(parsed.Errors);
        }

        // A feed's address is fetched, again and again, by calendar services that keep what they fetch.
        if (parsed.NearAddress is not null)
        {
            return ApiProblems.Validation(new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                [NearAddress.Key] = ["Not taken by a feed: calendar services keep the addresses they fetch (D183)."],
            });
        }

        string name = text.Format("feed.name.search", ("site", SiteName(site, http)));
        return await SendAsync(http, site, feeds, tenant, clock, parsed.Query, name, "listings.ics", ct).ConfigureAwait(false);
    }

    private static async Task<IResult> CollectionAsync(
        string slug, HttpContext http, ITenantContext tenant, SiteContext site, ICurationQueries curation, ISessionFeeds feeds, IClock clock, CancellationToken ct)
    {
        if (await curation.GetCollectionAsync(slug, tenant.Locale.Code, ct).ConfigureAwait(false) is not { } collection)
        {
            return ApiProblems.NotFound("No collection has that address.");
        }

        SearchQuery query = new() { TenantId = tenant.TenantId.Value, ListingIds = [.. collection.Entries.Select(e => e.ListingId)] };
        return await SendAsync(http, site, feeds, tenant, clock, query, collection.Title, $"{collection.Slug}.ics", ct).ConfigureAwait(false);
    }

    private static async Task<IResult> SendAsync(
        HttpContext http, SiteContext site, ISessionFeeds feeds, ITenantContext tenant, IClock clock, SearchQuery query, string name, string fileName, CancellationToken ct)
    {
        DateTimeOffset now = clock.UtcNow;
        IReadOnlyList<FeedSession> sessions = query.ListingIds is { Count: 0 }
            ? []
            : await feeds.SessionsAsync(query, now, now.AddDays(FeedCalendar.Days), FeedCalendar.MaxSessions, tenant.Locale.Code, ct).ConfigureAwait(false);
        Uri origin = Origin(site, http);
        string ics = FeedCalendar.ToIcs(name, sessions, s => new Uri(origin, $"/listings/{Uri.EscapeDataString(s.Slug)}"), now);
        return CalendarFeedResults.Send(http, ics, fileName);
    }

    private static Uri Origin(SiteContext site, HttpContext http) => site.BaseUrl ?? new Uri($"{http.Request.Scheme}://{http.Request.Host}/");

    private static string SiteName(SiteContext site, HttpContext http) => site.Site?.DisplayName ?? http.Request.Host.Host;
}

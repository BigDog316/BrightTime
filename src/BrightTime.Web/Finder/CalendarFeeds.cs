using BrightTime.Hosting.Calendars;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Integrations.Widgets;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Details;
using BrightTime.Modules.Opportunities.Search;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Geo;
using BrightTime.SharedKernel.Time;

namespace BrightTime.Web.Finder;

/// <summary>
/// The website's calendar feeds (D151), each the next 90 days' sessions of what its page shows: a
/// search (<see cref="SearchPath"/>, the page's own filters), a collection, and a calendar widget.
/// Public listings only, so they're kept a quarter hour by anyone, with an ETag.
/// </summary>
public static class CalendarFeeds
{
    public const string SearchPath = "/search/calendar.ics";

    public static IEndpointRouteBuilder MapCalendarFeeds(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet(SearchPath, async (
            HttpContext http, ITenantContext tenant, SiteContext site, IGeographyQueries geography, IOrganisationProfiles organisations, Text text, IClock clock) =>
        {
            Dictionary<string, string[]> values = SiteSearch.Filters(http.Request.Query);
            values.Remove("sort");
            FinderRequestParse parse = FinderRequestParser.Parse(values, tenant.TenantId.Value, tenant.Locale);
            if (!parse.IsValid)
            {
                return Results.BadRequest();
            }

            string? hood = values.GetValueOrDefault("hood")?.FirstOrDefault();
            IReadOnlyList<NeighbourhoodShape> hoods = string.IsNullOrWhiteSpace(hood)
                ? []
                : await geography.GetNeighbourhoodsAsync(tenant.Locale.Code, http.RequestAborted).ConfigureAwait(false);
            // A school and its radius, as the page has them; the page never puts an address in a feed (D183, D184).
            string? school = values.GetValueOrDefault(NearSchool.Key)?.FirstOrDefault();
            if (!NearAddress.TryParseRadius(values.GetValueOrDefault(NearAddress.RadiusKey)?.FirstOrDefault(), out Distance? radius)
                || (radius is not null && string.IsNullOrWhiteSpace(school))
                || (!string.IsNullOrWhiteSpace(school) && !string.IsNullOrWhiteSpace(hood)))
            {
                return Results.BadRequest();
            }

            IReadOnlyList<SchoolPlace> schools = string.IsNullOrWhiteSpace(school)
                ? []
                : await geography.GetSchoolPlacesAsync(http.RequestAborted).ConfigureAwait(false);
            SiteSearchFilters filters = await SiteSearch.NarrowAsync(
                    parse.Query!, hood, values.GetValueOrDefault("org")?.FirstOrDefault(), hoods, organisations, school, radius, schools, http.RequestAborted)
                .ConfigureAwait(false);
            return await SendAsync(http, site, tenant, clock, filters.Query, text.Format("feed.name.search", ("site", SiteName(site, http))), "brighttime-search.ics").ConfigureAwait(false);
        });

        endpoints.MapGet("/collections/{slug}/calendar.ics", async (
            string slug, HttpContext http, ITenantContext tenant, SiteContext site, ICurationQueries curation, IClock clock) =>
            await WidgetSearch.CollectionAsync(slug, tenant, curation, http.RequestAborted).ConfigureAwait(false) is { } found
                ? await SendAsync(http, site, tenant, clock, found.Query, found.Collection.Title, $"{found.Collection.Slug}.ics").ConfigureAwait(false)
                : Results.NotFound());

        // A calendar widget's own feed: its presets, which /search can't all say (categories).
        endpoints.MapGet("/embed/{key}/calendar.ics", async (
            string key, HttpContext http, ITenantContext tenant, SiteContext site, IGeographyQueries geography, ICurationQueries curation, IClock clock) =>
        {
            WidgetConfigs? widgets = http.RequestServices.GetService<WidgetConfigs>();
            if (widgets is null || await widgets.FindLiveAsync(key, http.RequestAborted).ConfigureAwait(false) is not { Kind: WidgetKinds.Calendar } widget)
            {
                return Results.NotFound();
            }

            SearchQuery? query = await WidgetSearch.QueryAsync(widget, tenant, geography, curation, ct: http.RequestAborted).ConfigureAwait(false);
            return query is null
                ? Results.NotFound()
                : await SendAsync(http, site, tenant, clock, query, widget.Label, $"{widget.Key}.ics").ConfigureAwait(false);
        });

        return endpoints;
    }

    private static async Task<IResult> SendAsync(HttpContext http, SiteContext site, ITenantContext tenant, IClock clock, SearchQuery query, string name, string fileName)
    {
        // Without a database (the sample finder) there are no sessions to read.
        ISessionFeeds? feeds = http.RequestServices.GetService<ISessionFeeds>();
        DateTimeOffset now = clock.UtcNow;
        IReadOnlyList<FeedSession> sessions = feeds is null || query.ListingIds is { Count: 0 }
            ? []
            : await feeds.SessionsAsync(query, now, now.AddDays(FeedCalendar.Days), FeedCalendar.MaxSessions, tenant.Locale.Code, http.RequestAborted).ConfigureAwait(false);
        Uri origin = site.BaseUrl ?? new Uri($"{http.Request.Scheme}://{http.Request.Host}/");
        string ics = FeedCalendar.ToIcs(name, sessions, s => new Uri(origin, $"/listings/{Uri.EscapeDataString(s.Slug)}"), now);
        return CalendarFeedResults.Send(http, ics, fileName);
    }

    private static string SiteName(SiteContext site, HttpContext http) => site.Site?.DisplayName ?? http.Request.Host.Host;
}

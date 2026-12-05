using BrightTime.Abstractions.Geocoding;
using BrightTime.Modules.Opportunities.Search;
using BrightTime.Modules.Platform.Contracts;
using Microsoft.Net.Http.Headers;

namespace BrightTime.Api.Public;

/// <summary>What the address suggestions say (D192): the labels, best first, and whether the geocoder answered.</summary>
public sealed record GeocodeSuggestions(bool Available, IReadOnlyList<string> Suggestions);

/// <summary>
/// <c>GET /api/v1/geocode?q=</c> (D192): addresses in the county matching what's been typed, for
/// the app's and the website's address fields, so neither talks to a geocoder itself (D8).
/// </summary>
/// <remarks>
/// Anonymous, as the search is, and limited by network (<c>Api:AddressSuggestionsPerMinute</c>)
/// since each call reaches the county's Nominatim. A partner's key is refused: the route has no
/// scope (D149). Nothing is logged, cached or kept: the answer says <c>no-store</c>, and only
/// labels come back, never a point.
/// </remarks>
public static class GeocodeEndpoints
{
    public const string RateLimit = "geocode";

    /// <summary>The query-string key for what's been typed.</summary>
    public const string QueryKey = "q";

    public static RouteGroupBuilder MapGeocodeEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.MapGet("/geocode", SuggestAsync)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimit);
        return api;
    }

    private static async Task<IResult> SuggestAsync(
        HttpContext http, IGeocoder geocoder, IGeographyQueries geography, CancellationToken ct)
    {
        http.Response.Headers[HeaderNames.CacheControl] = "no-store";
        AddressSuggestions found = await NearAddress.SuggestAsync(http.Request.Query[QueryKey].ToString(), geocoder, geography, ct).ConfigureAwait(false);
        return Results.Ok(new GeocodeSuggestions(found.Available, found.Places));
    }
}

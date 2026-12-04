using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using BrightTime.Abstractions.Geocoding;
using BrightTime.SharedKernel.Geo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BrightTime.Modules.Platform.Geocoding;

/// <summary>
/// The county's own Nominatim (Q7, D183): no family's typed address reaches a third party (D8).
/// </summary>
/// <remarks>
/// <para>
/// One <c>/search</c> per call, the best match only, inside the county's box. Its HTTP client has
/// no loggers, so the URL with the address in it is never written; nothing here logs, caches or
/// keeps a query, and a failure says only that the geocoder couldn't answer.
/// </para>
/// <para>
/// Accuracy comes from Nominatim's own ranks: 30 is an address or a building, 26 and 27 a street,
/// anything coarser a place, which distance never uses. A house number Nominatim placed along an
/// interpolation line (an OSM way tagged as one, or TIGER's) is <see cref="GeocodeAccuracy.Interpolated"/>.
/// </para>
/// </remarks>
public sealed class NominatimGeocoder(HttpClient http) : IGeocoder
{
    /// <summary>The longest query sent: an address, not an essay.</summary>
    public const int MaxQueryLength = 200;

    public bool IsConfigured => true;

    public Task<GeocodeResult?> GeocodeTransientAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        SearchAsync(query, within, cancellationToken);

    public Task<GeocodeResult?> GeocodeCacheableAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        SearchAsync(query, within, cancellationToken);

    /// <summary>The request path for a query: relative to the configured base.</summary>
    public static string PathFor(string query, GeoBox? within)
    {
        ArgumentNullException.ThrowIfNull(query);
        string q = query.Trim();
        if (q.Length > MaxQueryLength)
        {
            q = q[..MaxQueryLength];
        }

        string path = "search?format=jsonv2&limit=1&addressdetails=0&countrycodes=us&q=" + Uri.EscapeDataString(q);
        if (within is { } box)
        {
            // Nominatim's viewbox is x1,y1,x2,y2: west, north, east, south. Bounded keeps every match inside it.
            path += "&bounded=1&viewbox=" + string.Join(',', new[] { box.West, box.North, box.East, box.South }
                .Select(v => v.ToString("0.######", CultureInfo.InvariantCulture)));
        }

        return path;
    }

    /// <summary>How close a match is, from Nominatim's rank and what it matched.</summary>
    public static GeocodeAccuracy AccuracyOf(int placeRank, string? category, string? type, string? osmType) => placeRank switch
    {
        >= 30 when category == "building" => GeocodeAccuracy.Rooftop,
        >= 30 when category == "place" && type == "house" && osmType is "way" or "W" => GeocodeAccuracy.Interpolated,
        >= 30 => GeocodeAccuracy.Parcel,
        >= 26 => GeocodeAccuracy.Street,
        _ => GeocodeAccuracy.Locality,
    };

    private async Task<GeocodeResult?> SearchAsync(string query, GeoBox? within, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        Match[]? matches;
        try
        {
            using HttpResponseMessage response = await http.GetAsync(new Uri(PathFor(query, within), UriKind.Relative), cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new GeocoderUnavailableException(
                    "The geocoder answered " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ".");
            }

            await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            matches = await JsonSerializer.DeserializeAsync<Match[]>(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // Not wrapped: an inner exception's message is the transport's to word, and the rule is that none of it is the query.
            throw new GeocoderUnavailableException("The geocoder couldn't be reached.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GeocoderUnavailableException("The geocoder took too long.");
        }
        catch (JsonException)
        {
            throw new GeocoderUnavailableException("The geocoder's answer couldn't be read.");
        }

        if (matches is not [{ } best, ..]
            || !double.TryParse(best.Lat, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
            || !double.TryParse(best.Lon, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
            || lat is < -90 or > 90 || lon is < -180 or > 180)
        {
            return null;
        }

        Coordinate point = new(lat, lon);
        if (within is { } box && !box.Contains(point))
        {
            return null;
        }

        return new GeocodeResult(point, AccuracyOf(best.PlaceRank, best.Category, best.Type, best.OsmType), best.DisplayName);
    }

    private sealed record Match(
        [property: JsonPropertyName("lat")] string? Lat,
        [property: JsonPropertyName("lon")] string? Lon,
        [property: JsonPropertyName("place_rank")] int PlaceRank,
        [property: JsonPropertyName("category")] string? Category,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("osm_type")] string? OsmType,
        [property: JsonPropertyName("display_name")] string? DisplayName);
}

public static class GeocodingServices
{
    public const string Section = "Geocoding:Nominatim";

    /// <summary>
    /// <see cref="NominatimGeocoder"/> at <c>Geocoding:Nominatim:BaseUrl</c>, or <see cref="NoGeocoder"/>
    /// when that isn't set. <c>Geocoding:Nominatim:Timeout</c> bounds each call (3 seconds unless set):
    /// a family's search waits on it.
    /// </summary>
    public static IServiceCollection AddGeocoding(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string? configured = configuration[Section + ":BaseUrl"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            services.TryAddSingleton<IGeocoder>(NoGeocoder.Instance);
            return services;
        }

        if (!Uri.TryCreate(configured.EndsWith('/') ? configured : configured + "/", UriKind.Absolute, out Uri? baseUrl)
            || baseUrl.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException($"{Section}:BaseUrl must be an absolute http or https address.");
        }

        TimeSpan timeout = configuration.GetValue(Section + ":Timeout", TimeSpan.FromSeconds(3));
        services.AddHttpClient<IGeocoder, NominatimGeocoder>(c =>
            {
                c.BaseAddress = baseUrl;
                c.Timeout = timeout;
                c.DefaultRequestHeaders.UserAgent.ParseAdd("BrightTime/1.0");
            })
            // The default handlers log each request's URL, which here carries a family's address (D8).
            .RemoveAllLoggers();
        return services;
    }
}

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
/// One <c>/search</c> per call, up to <see cref="GeocodePlaces.MaxMatches"/> matches inside the
/// county's box, best first, each with a label of its street and town (D187). Its HTTP client has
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

    public Task<IReadOnlyList<GeocodeResult>> GeocodeTransientAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        SearchAsync(query, within, cancellationToken);

    public Task<IReadOnlyList<GeocodeResult>> GeocodeCacheableAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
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

        string path = "search?format=jsonv2&limit=" + GeocodePlaces.MaxMatches.ToString(CultureInfo.InvariantCulture) + "&addressdetails=1&countrycodes=us&q=" + Uri.EscapeDataString(q);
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

    /// <summary>Where a match is, most local first, as a neighbour would name it: a hamlet before the town it's in.</summary>
    private static readonly string[] PlaceKeys = ["hamlet", "village", "city", "town", "suburb", "municipality"];

    /// <summary>
    /// A match's short line: its number and street, or its name when it has no street, then the
    /// most local place a neighbour would name it by.
    /// </summary>
    public static string? LabelOf(string? name, IReadOnlyDictionary<string, string>? address)
    {
        string? Part(string key) => address is not null && address.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        string? street = Part("road") is { } road
            ? (Part("house_number") is { } number ? number + " " + road : road)
            : (string.IsNullOrWhiteSpace(name) ? null : name.Trim());
        string? place = PlaceKeys.Select(Part).FirstOrDefault(p => p is not null);
        string label = string.Join(", ", new[] { street, place }.Where(p => p is not null));
        return label.Length == 0 ? null : label;
    }

    private async Task<IReadOnlyList<GeocodeResult>> SearchAsync(string query, GeoBox? within, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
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

        List<GeocodeResult> found = [];
        foreach (Match match in (matches ?? []).Take(GeocodePlaces.MaxMatches))
        {
            if (match is null
                || !double.TryParse(match.Lat, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
                || !double.TryParse(match.Lon, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
                || !Coordinate.TryCreate(lat, lon, out Coordinate point)
                || (within is { } box && !box.Contains(point)))
            {
                continue;
            }

            found.Add(new GeocodeResult(point, AccuracyOf(match.PlaceRank, match.Category, match.Type, match.OsmType), match.DisplayName,
                LabelOf(match.Name, match.Address)));
        }

        return found;
    }

    private sealed record Match(
        [property: JsonPropertyName("lat")] string? Lat,
        [property: JsonPropertyName("lon")] string? Lon,
        [property: JsonPropertyName("place_rank")] int PlaceRank,
        [property: JsonPropertyName("category")] string? Category,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("osm_type")] string? OsmType,
        [property: JsonPropertyName("display_name")] string? DisplayName,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("address")] Dictionary<string, string>? Address);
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

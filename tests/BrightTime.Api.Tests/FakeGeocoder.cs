using System.Collections.Concurrent;
using BrightTime.Abstractions.Geocoding;
using BrightTime.SharedKernel.Geo;

namespace BrightTime.TestDoubles;

/// <summary>
/// A geocoder that knows only what a test tells it. Addresses are matched trimmed and in any case;
/// anything else isn't found. <see cref="Down"/> makes every call fail as an unreachable one would.
/// </summary>
public sealed class FakeGeocoder : IGeocoder
{
    private readonly ConcurrentDictionary<string, GeocodeResult[]> _answers = new(StringComparer.OrdinalIgnoreCase);

    public bool IsConfigured => true;

    public bool Down { get; set; }

    /// <summary>The box of the last call, to check the county was passed.</summary>
    public GeoBox? LastWithin { get; private set; }

    public void Answer(string query, double latitude, double longitude, GeocodeAccuracy accuracy = GeocodeAccuracy.Parcel)
    {
        ArgumentNullException.ThrowIfNull(query);
        _answers[query.Trim()] = [new GeocodeResult(new Coordinate(latitude, longitude), accuracy, null)];
    }

    /// <summary>Several matches for one query, best first, each with its label (D187).</summary>
    public void AnswerPlaces(string query, params (string Label, double Latitude, double Longitude)[] places)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(places);
        _answers[query.Trim()] = [.. places.Select(p => new GeocodeResult(new Coordinate(p.Latitude, p.Longitude), GeocodeAccuracy.Parcel, p.Label + ", NY", p.Label))];
    }

    public Task<IReadOnlyList<GeocodeResult>> GeocodeTransientAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        Find(query, within);

    public Task<IReadOnlyList<GeocodeResult>> GeocodeCacheableAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        Find(query, within);

    private Task<IReadOnlyList<GeocodeResult>> Find(string query, GeoBox? within)
    {
        ArgumentNullException.ThrowIfNull(query);
        LastWithin = within;
        if (Down)
        {
            throw new GeocoderUnavailableException("The fake geocoder is down.");
        }

        return Task.FromResult<IReadOnlyList<GeocodeResult>>(_answers.TryGetValue(query.Trim(), out GeocodeResult[]? found) ? found : []);
    }
}

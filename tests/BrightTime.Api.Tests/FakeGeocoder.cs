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
    private readonly ConcurrentDictionary<string, GeocodeResult> _answers = new(StringComparer.OrdinalIgnoreCase);

    public bool IsConfigured => true;

    public bool Down { get; set; }

    /// <summary>The box of the last call, to check the county was passed.</summary>
    public GeoBox? LastWithin { get; private set; }

    public void Answer(string query, double latitude, double longitude, GeocodeAccuracy accuracy = GeocodeAccuracy.Parcel)
    {
        ArgumentNullException.ThrowIfNull(query);
        _answers[query.Trim()] = new GeocodeResult(new Coordinate(latitude, longitude), accuracy, null);
    }

    public Task<GeocodeResult?> GeocodeTransientAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        Find(query, within);

    public Task<GeocodeResult?> GeocodeCacheableAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        Find(query, within);

    private Task<GeocodeResult?> Find(string query, GeoBox? within)
    {
        ArgumentNullException.ThrowIfNull(query);
        LastWithin = within;
        if (Down)
        {
            throw new GeocoderUnavailableException("The fake geocoder is down.");
        }

        return Task.FromResult(_answers.TryGetValue(query.Trim(), out GeocodeResult? found) ? found : null);
    }
}

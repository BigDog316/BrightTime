using BrightTime.SharedKernel.Geo;

namespace BrightTime.Abstractions.Geocoding;

/// <summary>How precisely an address resolved. Anything looser than <see cref="Street"/> is not good enough for a distance filter.</summary>
public enum GeocodeAccuracy
{
    Unknown,
    Locality,
    Street,
    Interpolated,
    Parcel,
    Rooftop,
}

public sealed record GeocodeResult(Coordinate Coordinate, GeocodeAccuracy Accuracy, string? FormattedAddress)
{
    /// <summary>Close enough to measure a distance from: a street or better (D183).</summary>
    public bool IsUsableForDistance => Accuracy >= GeocodeAccuracy.Street;
}

/// <summary>
/// Address to coordinate.
/// </summary>
/// <remarks>
/// Two rules, both from docs/plan/08-decisions.md D8. A family's typed address
/// is geocoded in-request and never persisted, never logged and never cached —
/// <see cref="GeocodeTransientAsync"/> exists to make that call site obvious.
/// Provider sites and schools are public locations and may be cached, which is
/// what <see cref="GeocodeCacheableAsync"/> is for.
/// <para>
/// Both return null when nothing matched inside <c>within</c>, and throw
/// <see cref="GeocoderUnavailableException"/> when the geocoder couldn't answer, so a caller can
/// tell "no such address" from "try again later".
/// </para>
/// </remarks>
public interface IGeocoder
{
    /// <summary>False when no geocoder is set up; every call then throws <see cref="GeocoderUnavailableException"/>.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Geocodes a value that must not be retained anywhere. Implementations must not cache, log or
    /// persist the query. Pass the county as <c>within</c>, so "12 Main St" isn't found three states away.
    /// </summary>
    Task<GeocodeResult?> GeocodeTransientAsync(string query, GeoBox? within, CancellationToken cancellationToken = default);

    /// <summary>Geocodes a public location, which may be cached.</summary>
    Task<GeocodeResult?> GeocodeCacheableAsync(string query, GeoBox? within, CancellationToken cancellationToken = default);
}

/// <summary>
/// The geocoder couldn't answer: not set up, unreachable, too slow, or it answered with an error.
/// Its message never carries the query.
/// </summary>
public sealed class GeocoderUnavailableException : Exception
{
    public GeocoderUnavailableException()
        : base("The geocoder couldn't answer.")
    {
    }

    public GeocoderUnavailableException(string message)
        : base(message)
    {
    }

    public GeocoderUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>No geocoder set up (Q7, D183): nothing is found, and every call says so.</summary>
public sealed class NoGeocoder : IGeocoder
{
    public static readonly NoGeocoder Instance = new();

    public bool IsConfigured => false;

    public Task<GeocodeResult?> GeocodeTransientAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        throw new GeocoderUnavailableException("No geocoder is set up.");

    public Task<GeocodeResult?> GeocodeCacheableAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        throw new GeocoderUnavailableException("No geocoder is set up.");
}

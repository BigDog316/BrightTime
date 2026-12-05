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

/// <summary>
/// One match. <c>Label</c> is a short line to tell it from other matches by, such as
/// "12 Main Street, Millbrook" (D187); <c>FormattedAddress</c> is the geocoder's whole line.
/// </summary>
public sealed record GeocodeResult(Coordinate Coordinate, GeocodeAccuracy Accuracy, string? FormattedAddress, string? Label = null)
{
    /// <summary>Close enough to measure a distance from: a street or better (D183).</summary>
    public bool IsUsableForDistance => Accuracy >= GeocodeAccuracy.Street;
}

/// <summary>
/// The different places a geocoder's matches name (D187): "12 Main St" may be in three towns.
/// </summary>
public static class GeocodePlaces
{
    /// <summary>The most matches a geocoder returns for one query.</summary>
    public const int MaxMatches = 5;

    /// <summary>
    /// Matches closer than this are one place: an address and its building, or two pieces of
    /// one road. Further apart, they may be in different towns, and the person has to say which.
    /// </summary>
    public const double SamePlaceMetres = 1000;

    /// <summary>The longest label, as long as an address may be.</summary>
    public const int MaxLabelLength = 200;

    /// <summary>
    /// The matches close enough to measure distance from, best first, with any within
    /// <see cref="SamePlaceMetres"/> of a better one left out. Each has a label of its own: two
    /// that would read alike take the geocoder's whole line instead.
    /// </summary>
    public static IReadOnlyList<GeocodeResult> Distinct(IEnumerable<GeocodeResult> matches)
    {
        ArgumentNullException.ThrowIfNull(matches);
        List<GeocodeResult> kept = [];
        foreach (GeocodeResult match in matches)
        {
            if (match.IsUsableForDistance && !kept.Exists(k => k.Coordinate.MetresTo(match.Coordinate) < SamePlaceMetres))
            {
                kept.Add(match);
            }
        }

        string[] shortLabels = [.. kept.Select(m => Clip(m.Label ?? m.FormattedAddress ?? m.Coordinate.ToString()))];
        return [.. kept.Select((m, i) => m with
        {
            Label = shortLabels.Count(l => string.Equals(l, shortLabels[i], StringComparison.OrdinalIgnoreCase)) == 1 || m.FormattedAddress is null
                ? shortLabels[i]
                : Clip(m.FormattedAddress),
        })];
    }

    private static string Clip(string text)
    {
        string trimmed = text.Trim();
        return trimmed.Length <= MaxLabelLength ? trimmed : trimmed[..MaxLabelLength].TrimEnd();
    }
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
/// Both return the matches inside <c>within</c>, best first and at most
/// <see cref="GeocodePlaces.MaxMatches"/>, or none, and throw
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
    Task<IReadOnlyList<GeocodeResult>> GeocodeTransientAsync(string query, GeoBox? within, CancellationToken cancellationToken = default);

    /// <summary>Geocodes a public location, which may be cached.</summary>
    Task<IReadOnlyList<GeocodeResult>> GeocodeCacheableAsync(string query, GeoBox? within, CancellationToken cancellationToken = default);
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

    public Task<IReadOnlyList<GeocodeResult>> GeocodeTransientAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        throw new GeocoderUnavailableException("No geocoder is set up.");

    public Task<IReadOnlyList<GeocodeResult>> GeocodeCacheableAsync(string query, GeoBox? within, CancellationToken cancellationToken = default) =>
        throw new GeocoderUnavailableException("No geocoder is set up.");
}

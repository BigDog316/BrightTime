using BrightTime.Abstractions.Geocoding;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Geo;

namespace BrightTime.Modules.Opportunities.Search;

/// <summary>What became of a typed address.</summary>
public enum NearAddressOutcome
{
    /// <summary>No address was given.</summary>
    None,

    /// <summary>Found in the county, to a street or better.</summary>
    Found,

    /// <summary>Not found in the county, or only as a town or a postcode.</summary>
    NotFound,

    /// <summary>No geocoder is set up, or it couldn't answer: search without the address and say so.</summary>
    Unavailable,
}

public sealed record NearAddressResult(NearAddressOutcome Outcome, Coordinate? Origin)
{
    public static readonly NearAddressResult None = new(NearAddressOutcome.None, null);
}

/// <summary>
/// "Near an address" in the finder and the public API (D8, D183): the address is geocoded inside the
/// request and nothing of it outlives the request.
/// </summary>
/// <remarks>
/// Only the point found is returned, never the address as the geocoder wrote it back, so nothing
/// further down the request has the address to keep. The search uses the point as its origin, as
/// it uses a neighbourhood's centre for a signed-in person's anchor (D33).
/// </remarks>
public static class NearAddress
{
    /// <summary>The query-string key, on the website and in the API.</summary>
    public const string Key = "nearAddress";

    /// <summary>The radius, in whole metres, which needs an address or a school (D184).</summary>
    public const string RadiusKey = "radiusM";

    public const int MaxLength = 200;

    /// <summary>The website's choices of radius, in metres: kilometres, as each result's distance is given.</summary>
    public static readonly int[] RadiusChoices = [1_000, 2_000, 5_000, 10_000, 25_000];

    /// <summary>A radius as typed: blank is none, and anything but whole metres in the search's range is refused.</summary>
    public static bool TryParseRadius(string? text, out Distance? radius)
    {
        radius = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (int.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int metres)
            && metres is >= Distance.MinSearchRadiusMetres and <= Distance.MaxSearchRadiusMetres)
        {
            radius = new Distance(metres);
            return true;
        }

        return false;
    }

    public static async Task<NearAddressResult> ResolveAsync(
        string? address, IGeocoder geocoder, IGeographyQueries geography, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geocoder);
        ArgumentNullException.ThrowIfNull(geography);
        string text = address?.Trim() ?? "";
        if (text.Length == 0)
        {
            return NearAddressResult.None;
        }

        if (!geocoder.IsConfigured)
        {
            return new NearAddressResult(NearAddressOutcome.Unavailable, null);
        }

        GeoBox? county = await geography.GetExtentAsync(cancellationToken).ConfigureAwait(false);
        GeocodeResult? found;
        try
        {
            found = await geocoder.GeocodeTransientAsync(text, county, cancellationToken).ConfigureAwait(false);
        }
        catch (GeocoderUnavailableException)
        {
            return new NearAddressResult(NearAddressOutcome.Unavailable, null);
        }

        return found is { IsUsableForDistance: true }
            ? new NearAddressResult(NearAddressOutcome.Found, found.Coordinate)
            : new NearAddressResult(NearAddressOutcome.NotFound, null);
    }
}

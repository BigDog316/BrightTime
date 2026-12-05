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

    /// <summary>Found in more than one place in the county (D187): the person says which, from <c>Choices</c>.</summary>
    Choose,
}

/// <summary>
/// What a typed address came to. <c>Choices</c> are the places to choose from when it's
/// <see cref="NearAddressOutcome.Choose"/>; <c>Chosen</c> is the one chosen, when the search is near it.
/// </summary>
public sealed record NearAddressResult(NearAddressOutcome Outcome, Coordinate? Origin)
{
    public static readonly NearAddressResult None = new(NearAddressOutcome.None, null);

    public IReadOnlyList<string> Choices { get; init; } = [];

    public string? Chosen { get; init; }
}

/// <summary>
/// Addresses in the county matching what's been typed so far (D192), as their labels, best first.
/// <c>Available</c> is false when no geocoder is set up or it couldn't answer.
/// </summary>
public sealed record AddressSuggestions(bool Available, IReadOnlyList<string> Places)
{
    public static readonly AddressSuggestions None = new(true, []);
}

/// <summary>
/// "Near an address" in the finder and the public API (D8, D183): the address is geocoded inside the
/// request and nothing of it outlives the request.
/// </summary>
/// <remarks>
/// Only the point found is returned, never the address as the geocoder wrote it back, so nothing
/// further down the request has the address to keep. The search uses the point as its origin, as
/// it uses a neighbourhood's centre for a signed-in person's anchor (D33).
/// <para>
/// An address found in places more than <see cref="GeocodePlaces.SamePlaceMetres"/> apart is
/// the person's to settle (D187): the search doesn't run, and each place's label comes back to
/// choose from. The choice is sent with the same address as <see cref="ChoiceKey"/>, and the
/// address is looked up again and the match with that label taken, so no point rides in the
/// URL. A choice that no longer matches anything asks again.
/// </para>
/// </remarks>
public static class NearAddress
{
    /// <summary>The query-string key, on the website and in the API.</summary>
    public const string Key = "nearAddress";

    /// <summary>The radius, in whole metres, which needs an address or a school (D184).</summary>
    public const string RadiusKey = "radiusM";

    /// <summary>The query-string key for which of an address's places was meant (D187), as its label.</summary>
    public const string ChoiceKey = "addressChoice";

    public const int MaxLength = 200;

    /// <summary>The fewest characters worth suggesting from: a house number and part of a street.</summary>
    public const int MinSuggestLength = 6;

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

    /// <summary>
    /// The county's addresses matching <paramref name="typed"/> so far (D192), for the person to
    /// pick from while typing: the same lookup as a search's, kept as nowhere as a search's, and
    /// only the labels come back, never a point. Each label is itself an address the search finds.
    /// </summary>
    /// <remarks>
    /// The geocoder matches whole words, so a half-typed last word may find nothing until it's
    /// finished. Fewer than <see cref="MinSuggestLength"/> characters asks nothing.
    /// </remarks>
    public static async Task<AddressSuggestions> SuggestAsync(
        string? typed, IGeocoder geocoder, IGeographyQueries geography, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geocoder);
        ArgumentNullException.ThrowIfNull(geography);
        string text = typed?.Trim() ?? "";
        if (text.Length < MinSuggestLength)
        {
            return AddressSuggestions.None;
        }

        if (!geocoder.IsConfigured)
        {
            return new AddressSuggestions(false, []);
        }

        if (text.Length > MaxLength)
        {
            text = text[..MaxLength];
        }

        GeoBox? county = await geography.GetExtentAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<GeocodeResult> places = GeocodePlaces.Distinct(await geocoder.GeocodeTransientAsync(text, county, cancellationToken).ConfigureAwait(false));
            return new AddressSuggestions(true, [.. places.Select(p => p.Label!)]);
        }
        catch (GeocoderUnavailableException)
        {
            return new AddressSuggestions(false, []);
        }
    }

    /// <summary>The address, near the place labelled <paramref name="choice"/> when it's found in more than one.</summary>
    public static async Task<NearAddressResult> ResolveAsync(
        string? address, string? choice, IGeocoder geocoder, IGeographyQueries geography, CancellationToken cancellationToken = default)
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
        IReadOnlyList<GeocodeResult> places;
        try
        {
            places = GeocodePlaces.Distinct(await geocoder.GeocodeTransientAsync(text, county, cancellationToken).ConfigureAwait(false));
        }
        catch (GeocoderUnavailableException)
        {
            return new NearAddressResult(NearAddressOutcome.Unavailable, null);
        }

        string? chosen = choice?.Trim();
        GeocodeResult? found = places switch
        {
            [] => null,
            [{ } only] => only,
            _ => places.FirstOrDefault(p => string.Equals(p.Label, chosen, StringComparison.OrdinalIgnoreCase)),
        };
        if (found is not null)
        {
            return new NearAddressResult(NearAddressOutcome.Found, found.Coordinate) { Chosen = places.Count > 1 ? found.Label : null };
        }

        return places.Count == 0
            ? new NearAddressResult(NearAddressOutcome.NotFound, null)
            : new NearAddressResult(NearAddressOutcome.Choose, null) { Choices = [.. places.Select(p => p.Label!)] };
    }
}

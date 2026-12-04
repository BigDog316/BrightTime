using BrightTime.Modules.Platform.Contracts;

namespace BrightTime.Modules.Opportunities.Search;

/// <summary>
/// "Near a school" in the finder and the public API (D184): a school is the county's own reference
/// data with a place, so nothing is geocoded and the search's origin is the school's point.
/// </summary>
/// <remarks>
/// One place per search: a neighbourhood, a school or an address. A radius, from
/// <see cref="BrightTime.SharedKernel.Geo.DistanceUnits.RadiusChoices"/> in the tenant's unit on the website,
/// narrows to listings that close.
/// </remarks>
public static class NearSchool
{
    /// <summary>The query-string key, on the website and in the API: the school's id.</summary>
    public const string Key = "nearSchool";

    /// <summary>The school by its id, among those with a place; null when <paramref name="text"/> names none of them.</summary>
    public static SchoolPlace? Find(string? text, IReadOnlyList<SchoolPlace> schools)
    {
        ArgumentNullException.ThrowIfNull(schools);
        return Guid.TryParse(text?.Trim(), out Guid id) ? schools.FirstOrDefault(s => s.Id == id) : null;
    }
}

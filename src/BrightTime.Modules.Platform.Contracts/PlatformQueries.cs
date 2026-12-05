using BrightTime.SharedKernel.Geo;

namespace BrightTime.Modules.Platform.Contracts;

/// <summary>A taxonomy term as other modules see it: its vocabulary, its stable code, and a display name.</summary>
public sealed record TermSummary(Guid Id, string Vocabulary, string Code, string? Name);

/// <summary>An active term of one vocabulary, for a picker: parent for grouping, order for display.</summary>
public sealed record VocabularyTerm(Guid Id, string Code, string Name, Guid? ParentId, short SortOrder);

/// <summary>Taxonomy lookups for other modules. Read-only and tenant-scoped by the caller's context.</summary>
public interface ITaxonomyQueries
{
    /// <summary>
    /// The named terms, with display names in <paramref name="locale"/>, falling back to English
    /// and then to none. Inactive terms are returned too: a listing tagged before a term was
    /// retired still needs its facet until it is re-tagged.
    /// </summary>
    Task<IReadOnlyList<TermSummary>> GetTermsAsync(
        IReadOnlyCollection<Guid> termIds,
        string locale,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The active terms of a vocabulary, in display order, named in <paramref name="locale"/>
    /// with English fallback and then the code. For editors' pickers; a retired term is not offered.
    /// </summary>
    Task<IReadOnlyList<VocabularyTerm>> GetVocabularyAsync(
        string vocabulary,
        string locale,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A neighbourhood's outline for the public map: rings of (longitude, latitude), outer first,
/// already simplified. A boundary drawn by the organiser, never a site's location.
/// </summary>
public sealed record NeighbourhoodShape(
    Guid Id,
    string Code,
    string Name,
    IReadOnlyList<IReadOnlyList<(double Longitude, double Latitude)>> Rings,
    double CentroidLongitude,
    double CentroidLatitude);

/// <summary>
/// A current neighbourhood by code and name, whether or not its boundary is drawn (D141), and the
/// code of the area it sits in (its town), if any (D146).
/// </summary>
public sealed record NeighbourhoodEntry(Guid Id, string Code, string Name, string? ParentCode = null);

/// <summary>A school district in the county (<c>platform.school_district</c>), for naming a district connection (D158).</summary>
public sealed record SchoolDistrictEntry(Guid Id, string Name);

/// <summary>A school (<c>platform.school</c>), for matching a district's schools to the county's own (D160).</summary>
public sealed record SchoolEntry(Guid Id, Guid? DistrictId, string Name, string? NcesSchoolId);

/// <summary>An active school with a place: somewhere to search near (D184). Reference data, no student in it.</summary>
public sealed record SchoolPlace(Guid Id, string Name, Coordinate Location);

/// <summary>Place-name lookups for other modules.</summary>
public interface IGeographyQueries
{
    /// <summary>
    /// Every current neighbourhood (the smallest kind of area), named in <paramref name="locale"/>
    /// and ordered by name: census figures need a neighbourhood's code, not its outline.
    /// </summary>
    Task<IReadOnlyList<NeighbourhoodEntry>> GetNeighbourhoodListAsync(string locale, CancellationToken cancellationToken = default);

    /// <summary>The tenant's neighbourhoods (the smallest areas, not towns or the county), named in <paramref name="locale"/>.</summary>
    Task<IReadOnlyList<NeighbourhoodShape>> GetNeighbourhoodsAsync(
        string locale,
        CancellationToken cancellationToken = default);

    /// <summary>Neighbourhood names in <paramref name="locale"/>, falling back to English.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetNeighbourhoodNamesAsync(
        IReadOnlyCollection<Guid> neighbourhoodIds,
        string locale,
        CancellationToken cancellationToken = default);

    /// <summary>The current neighbourhood (the smallest kind of area) whose boundary covers a point, or null outside them all (D137).</summary>
    Task<Guid?> GetNeighbourhoodAtAsync(double longitude, double latitude, CancellationToken cancellationToken = default);

    /// <summary>The county's school districts, by name (D158).</summary>
    Task<IReadOnlyList<SchoolDistrictEntry>> GetSchoolDistrictsAsync(CancellationToken cancellationToken = default);

    /// <summary>The county's active schools, by name (D160).</summary>
    Task<IReadOnlyList<SchoolEntry>> GetSchoolsAsync(CancellationToken cancellationToken = default);

    /// <summary>The county's active schools that have a place, by name: "near a school" in the finder (D184).</summary>
    Task<IReadOnlyList<SchoolPlace>> GetSchoolPlacesAsync(CancellationToken cancellationToken = default);

    /// <summary>The box around every current area the county has, or null with none: where an address may be found (D183).</summary>
    Task<GeoBox?> GetExtentAsync(CancellationToken cancellationToken = default);
}

/// <summary>Sample data has no map: no neighbourhood shapes, no names beyond the listings' own.</summary>
public sealed class NoGeography : IGeographyQueries
{
    public Task<IReadOnlyList<NeighbourhoodEntry>> GetNeighbourhoodListAsync(string locale, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<NeighbourhoodEntry>>([]);

    public Task<IReadOnlyList<NeighbourhoodShape>> GetNeighbourhoodsAsync(string locale, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<NeighbourhoodShape>>([]);

    public Task<IReadOnlyDictionary<Guid, string>> GetNeighbourhoodNamesAsync(
        IReadOnlyCollection<Guid> neighbourhoodIds,
        string locale,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());

    public Task<Guid?> GetNeighbourhoodAtAsync(double longitude, double latitude, CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(null);

    public Task<IReadOnlyList<SchoolDistrictEntry>> GetSchoolDistrictsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SchoolDistrictEntry>>([]);

    public Task<IReadOnlyList<SchoolEntry>> GetSchoolsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SchoolEntry>>([]);

    public Task<IReadOnlyList<SchoolPlace>> GetSchoolPlacesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SchoolPlace>>([]);

    public Task<GeoBox?> GetExtentAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<GeoBox?>(null);
}

/// <summary>Per-tenant switches (<c>platform.feature_flag</c>). An absent flag is off.</summary>
public interface IFeatureFlags
{
    Task<bool> IsEnabledAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The keys switched on that start with <paramref name="prefix"/>: a family of flags in one read (D99).</summary>
    Task<IReadOnlySet<string>> EnabledAsync(string prefix, CancellationToken cancellationToken = default);
}

/// <summary>The flags the code reads. Keys are stable: tenants set them by name.</summary>
public static class FeatureFlagKeys
{
    /// <summary>Approving an organisation needs a current certificate of insurance on the vetting checklist.</summary>
    public const string VettingInsuranceRequired = "vetting.insurance_required";

    /// <summary>
    /// District connections may be recorded and switched on (D158). Off until the county has a
    /// district integration in scope. While it's off, no connection can be made, changed or
    /// switched on, and none counts as live, whatever its own switch says.
    /// </summary>
    public const string DistrictConnections = "integrations.district_connections";

    /// <summary>
    /// Signing in with a school's provider (D162): the providers configured as
    /// <c>Auth:External:&lt;key&gt;:School</c>, Clever and ClassLink. Off until the county has
    /// agreed it with its districts. While it's off they're neither offered nor honoured, and the
    /// connections people made stay but sign nobody in.
    /// </summary>
    public const string SchoolSignIn = "integrations.school_sign_in";

    /// <summary>
    /// Reminders by text (D188). Off until the county's number is registered for texting (A2P
    /// 10DLC, Q9) and Twilio is configured. While it's off, no phone can be added, nothing is
    /// texted, and the phones people added stay but are sent nothing.
    /// </summary>
    public const string Texts = "notify.texts";
}

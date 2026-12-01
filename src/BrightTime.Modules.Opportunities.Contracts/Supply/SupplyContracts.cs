namespace BrightTime.Modules.Opportunities.Contracts;

/// <summary>
/// One running program at one of its sites (D141, D142): the site's neighbourhood and location
/// (null when it's placed only at its neighbourhood), the program's ages (null for no bound), its
/// seats there (its listed capacity split evenly across its sites, null when it lists none),
/// whether it's free to attend (free, or paying a stipend), its lowest price (0 when free, null when
/// not given), and its category (its primary category's parent if it has one, or the category itself).
/// </summary>
public sealed record SupplyProgram(
    Guid ListingId, Guid SiteId, Guid? NeighbourhoodId, double? Longitude, double? Latitude,
    int? AgeMin, int? AgeMax, decimal? Seats, bool IsFree, int? LowestCostCents, Guid? CategoryId);

/// <summary>
/// A listing as the analytics rollup slices by it (D144): its organisation, its neighbourhood (its
/// first active site's), its category (as <see cref="SupplyProgram"/>), how it's run, whether it
/// was published and live at the moment asked about, and its title, for an organisation's own
/// dashboard (D145).
/// </summary>
public sealed record ListingFacts(Guid ListingId, Guid OrgId, Guid? NeighbourhoodId, Guid? CategoryId, string Modality, bool Live, string Title = "");

/// <summary>What the county offers young people, as the landscape counts it against need.</summary>
public interface ISupplyQueries
{
    /// <summary>
    /// Published in-person (or hybrid) programs live at <paramref name="from"/> with a meeting that
    /// isn't cancelled starting in [<paramref name="from"/>, <paramref name="to"/>), one row per
    /// active site.
    /// </summary>
    Task<IReadOnlyList<SupplyProgram>> RunningAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    /// <summary>These listings' facts, live or not at <paramref name="at"/> (D144).</summary>
    Task<IReadOnlyList<ListingFacts>> ListingFactsAsync(IReadOnlyCollection<Guid> listingIds, DateTimeOffset at, CancellationToken cancellationToken = default);
}

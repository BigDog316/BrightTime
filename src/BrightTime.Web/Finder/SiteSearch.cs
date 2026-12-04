using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Search;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Geo;
using BrightTime.SharedKernel.Text;

namespace BrightTime.Web.Finder;

/// <summary>What a search page's filters come to: the finder's query, and the neighbourhood, school and organisation it was narrowed to.</summary>
public sealed record SiteSearchFilters(SearchQuery Query, NeighbourhoodShape? Hood, OrganisationProfile? Organisation, IReadOnlyList<Phrase> Notices)
{
    public SchoolPlace? School { get; init; }
}

/// <summary>
/// The website's search (<c>/search</c>) beyond what <see cref="FinderRequestParser"/> reads: a
/// neighbourhood by its code, a school by its id with a radius (D184), and an organisation by its
/// page's slug. The page and its calendar feed (D151) both come here, so a feed always holds what
/// the page lists. An address is the page's alone: a feed never carries one (D183).
/// </summary>
public static class SiteSearch
{
    /// <summary>The query-string keys the search reads, besides the page's own (<c>after</c>, <c>view</c>, <c>lang</c>).</summary>
    public static readonly string[] FilterKeys = ["q", "kind", "age", "free", "maxDollars", "sort", "hood", "org", NearSchool.Key, NearAddress.RadiusKey];

    /// <param name="parsed">The query <see cref="FinderRequestParser"/> read.</param>
    /// <param name="hood">A neighbourhood's code, as the URL gives it.</param>
    /// <param name="org">An organisation page's slug, as the URL gives it.</param>
    /// <param name="hoods">The neighbourhoods <paramref name="hood"/> is looked up in.</param>
    /// <param name="organisations">Where <paramref name="org"/> is looked up.</param>
    /// <param name="school">A school's id, as the URL gives it: its place becomes the search's origin.</param>
    /// <param name="radius">How far from the school; the caller has checked it.</param>
    /// <param name="schools">The schools <paramref name="school"/> is looked up in.</param>
    /// <param name="ct">The request's token.</param>
    public static async Task<SiteSearchFilters> NarrowAsync(
        SearchQuery parsed, string? hood, string? org, IReadOnlyList<NeighbourhoodShape> hoods, IOrganisationProfiles organisations,
        string? school = null, Distance? radius = null, IReadOnlyList<SchoolPlace>? schools = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(hoods);
        ArgumentNullException.ThrowIfNull(organisations);

        List<Phrase> notices = [];
        SearchQuery query = parsed;
        NeighbourhoodShape? shape = null;
        if (!string.IsNullOrWhiteSpace(hood))
        {
            shape = hoods.FirstOrDefault(h => string.Equals(h.Code, hood.Trim(), StringComparison.OrdinalIgnoreCase));
            if (shape is null)
            {
                notices.Add(Phrase.Of("finder.notice.unknown_neighbourhood"));
            }
            else
            {
                query = query with { AllFacets = [.. query.AllFacets ?? [], ListingFacets.NeighbourhoodToken(shape.Id)] };
            }
        }

        SchoolPlace? place = null;
        if (!string.IsNullOrWhiteSpace(school))
        {
            place = NearSchool.Find(school, schools ?? []);
            if (place is null)
            {
                notices.Add(Phrase.Of("finder.notice.unknown_school"));
            }
            else
            {
                query = query with { Origin = place.Location, Radius = radius };
            }
        }

        OrganisationProfile? organisation = null;
        if (!string.IsNullOrWhiteSpace(org))
        {
            organisation = await organisations.GetAsync(org.Trim(), ct).ConfigureAwait(false);
            if (organisation is null)
            {
                notices.Add(Phrase.Of("finder.notice.unknown_organisation"));
            }
            else
            {
                query = query with { OrganisationId = organisation.Id.Value };
            }
        }

        return new SiteSearchFilters(query, shape, organisation, notices) { School = place };
    }

    /// <summary>The same address with <c>webcal:</c> in place of its scheme, which opens a calendar app to subscribe.</summary>
    public static string Webcal(Uri feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return "webcal" + feed.AbsoluteUri[feed.Scheme.Length..];
    }

    /// <summary>The request's filters, for a feed or a subscribe link: only <see cref="FilterKeys"/>, and the language.</summary>
    public static Dictionary<string, string[]> Filters(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.Where(q => FilterKeys.Contains(q.Key, StringComparer.Ordinal) || q.Key == "lang")
            .ToDictionary(q => q.Key, q => q.Value.Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToArray(), StringComparer.Ordinal);
    }
}

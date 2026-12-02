using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Paging;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Opportunities.Details;

/// <summary>
/// The sessions behind a calendar feed or a calendar widget (D151). The finder picks the listings,
/// so a feed can never show what the search page wouldn't; one query then reads their occurrences,
/// and the places are described as the listing's page describes them.
/// </summary>
public sealed class SessionFeeds(
    OpportunitiesDbContext db,
    IListingFinder finder,
    IDirectoryQueries directory,
    IGeographyQueries geography) : ISessionFeeds
{
    /// <summary>How many listings a feed draws on: three of the finder's largest pages, soonest first.</summary>
    public const int MaxListings = 3 * PageSize.Max;

    public async Task<IReadOnlyList<FeedSession>> SessionsAsync(
        SearchQuery query, DateTimeOffset from, DateTimeOffset to, int maxSessions, string locale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (maxSessions <= 0 || to <= from)
        {
            return [];
        }

        Dictionary<Guid, FinderItem> listings = await ListingsAsync(query, from, to, cancellationToken).ConfigureAwait(false);
        if (listings.Count == 0)
        {
            return [];
        }

        Guid[] ids = [.. listings.Keys];
        List<Meeting> meetings = await db.InTransactionAsync(async ct =>
            await (from o in db.Occurrences.AsNoTracking()
                   join l in db.Listings.AsNoTracking() on o.ListingId equals l.Id
                   where ids.Contains(l.Id) && l.Status == "published"
                         && (l.PublishAt == null || l.PublishAt <= @from) && (l.ExpiresAt == null || l.ExpiresAt > @from)
                         && !o.IsCancelled && o.StartsAt >= @from && o.StartsAt < to
                   orderby o.StartsAt, o.ListingId
                   select new Meeting(o.ListingId, o.SiteId, o.StartsAt, o.EndsAt))
                .Take(maxSessions).ToListAsync(ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (meetings.Count == 0)
        {
            return [];
        }

        Guid[] siteIds = [.. meetings.Where(m => m.SiteId is not null).Select(m => m.SiteId!.Value).Distinct()];
        Dictionary<Guid, SiteSummary> sites = siteIds.Length == 0
            ? []
            : (await directory.GetSitesAsync(siteIds, cancellationToken).ConfigureAwait(false)).Where(s => s.IsActive).ToDictionary(s => s.SiteId);
        Guid[] hoods = [.. sites.Values.Where(s => s.NeighbourhoodId is not null).Select(s => s.NeighbourhoodId!.Value).Distinct()];
        IReadOnlyDictionary<Guid, string> hoodNames = hoods.Length == 0
            ? new Dictionary<Guid, string>()
            : await geography.GetNeighbourhoodNamesAsync(hoods, locale, cancellationToken).ConfigureAwait(false);
        IReadOnlyDictionary<Guid, string> orgNames = await directory
            .GetOrganisationNamesAsync([.. listings.Values.Select(l => l.OrganisationId.Value).Distinct()], cancellationToken).ConfigureAwait(false);

        string? Place(Guid? siteId)
        {
            if (siteId is not { } id || !sites.TryGetValue(id, out SiteSummary? s))
            {
                return null;
            }

            string? hood = s.NeighbourhoodId is { } h && hoodNames.TryGetValue(h, out string? name) ? name : null;
            return PublicPlace.Describe(s.Name, s.IsAddressPublic, s.AddressLine1, s.AddressLine2, s.Locality, s.PostalCode, hood);
        }

        return [.. meetings.Select(m =>
        {
            FinderItem l = listings[m.ListingId];
            return new FeedSession(l.ListingId.Value, l.Slug, l.Title, l.Summary, orgNames.GetValueOrDefault(l.OrganisationId.Value, ""), m.StartsAt, m.EndsAt, Place(m.SiteId));
        })];
    }

    /// <summary>What the search finds with a session in the window, soonest first, page by page up to <see cref="MaxListings"/>.</summary>
    private async Task<Dictionary<Guid, FinderItem>> ListingsAsync(SearchQuery query, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        Dictionary<Guid, FinderItem> found = [];
        SearchQuery page = query with
        {
            WindowStart = from,
            WindowEnd = to,
            Sort = SearchSort.Soonest,
            After = null,
            AsOf = Cursor.Precision(from),
            PageSize = new PageSize(PageSize.Max),
        };

        while (found.Count < MaxListings)
        {
            FinderPage result = await finder.SearchAsync(page, ct).ConfigureAwait(false);
            foreach (FinderItem item in result.Items)
            {
                found.TryAdd(item.ListingId.Value, item);
            }

            if (result.NextCursor is null || !Cursor.TryDecode(result.NextCursor, out Cursor next))
            {
                break;
            }

            page = page with { After = next };
        }

        return found;
    }

    private sealed record Meeting(Guid ListingId, Guid? SiteId, DateTimeOffset StartsAt, DateTimeOffset EndsAt);
}

/// <summary>A place as the public sees it: a private site gives only its name and neighbourhood.</summary>
internal static class PublicPlace
{
    public static string Describe(string name, bool isAddressPublic, string? line1, string? line2, string? locality, string? postalCode, string? neighbourhood)
    {
        IEnumerable<string?> parts = isAddressPublic ? [name, line1, line2, locality, postalCode] : [name, neighbourhood];
        return string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }
}

namespace BrightTime.Modules.Opportunities.Contracts;

/// <summary>
/// One meeting of a published listing, as a calendar feed or a calendar widget shows it (D151).
/// <see cref="Location"/> is what the listing's page shows of the place: a private site's name and
/// neighbourhood, never its street address; null when the session has no site.
/// </summary>
public sealed record FeedSession(
    Guid ListingId,
    string Slug,
    string Title,
    string Summary,
    string OrganisationName,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string? Location);

/// <summary>
/// The sessions of what a search finds (D151): the finder chooses the listings, under its own rules
/// (published, an approved organisation's, live), and their materialised occurrences are the sessions.
/// </summary>
public interface ISessionFeeds
{
    /// <summary>
    /// The sessions starting in [<paramref name="from"/>, <paramref name="to"/>) of the listings
    /// <paramref name="query"/> finds with a session in that window (at most <c>MaxListings</c>, soonest
    /// first), cancelled ones left out, earliest first and at most <paramref name="maxSessions"/>.
    /// The query's window, sort, cursor and page size are the feed's own.
    /// </summary>
    Task<IReadOnlyList<FeedSession>> SessionsAsync(
        SearchQuery query, DateTimeOffset from, DateTimeOffset to, int maxSessions, string locale, CancellationToken cancellationToken = default);
}

using System.Globalization;
using BrightTime.Modules.Opportunities.Contracts;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;

namespace BrightTime.Modules.Opportunities.Details;

/// <summary>
/// The "add to calendar" file for a listing: one event per upcoming session.
/// </summary>
/// <remarks>
/// <para>
/// The sessions are written out one by one, in UTC, rather than as the session's
/// recurrence rule. The occurrences are what the projection already resolved (DST gaps,
/// cancellations and exceptions included), so the file says exactly what the page says,
/// and no calendar client has to re-run a rule it might interpret differently. The cost is
/// that the file is a snapshot of the next sessions the page lists, not the whole season.
/// </para>
/// <para>
/// The location is what the page shows and nothing more: a private site contributes only
/// its name and neighbourhood, never a street address.
/// </para>
/// </remarks>
public static class ListingCalendar
{
    public const string ContentType = "text/calendar; charset=utf-8";

    public static string ToIcs(ListingDetail listing, Uri pageUrl, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(listing);
        ArgumentNullException.ThrowIfNull(pageUrl);

        var calendar = new Ical.Net.Calendar { ProductId = "-//BrightTime//Listing calendar//EN" };
        calendar.AddProperty("X-WR-CALNAME", listing.Title);

        string? location = Location(listing);
        string description = $"{listing.Summary}\n\n{listing.OrganisationName}\n{pageUrl}";

        foreach (ListingTime session in listing.Upcoming)
        {
            calendar.Events.Add(new CalendarEvent
            {
                Uid = Uid(listing.Id.Value, session.StartsAt),
                DtStamp = new CalDateTime(generatedAt.UtcDateTime),
                Start = new CalDateTime(session.StartsAt.UtcDateTime),
                End = new CalDateTime(session.EndsAt.UtcDateTime),
                Summary = listing.Title,
                Description = description,
                Location = location,
                Url = pageUrl,
            });
        }

        return new CalendarSerializer().SerializeToString(calendar)
            ?? throw new InvalidOperationException("The calendar serializer returned nothing.");
    }

    /// <summary>The first place, as the page shows it. Online-only listings have none.</summary>
    internal static string? Location(ListingDetail listing)
    {
        if (listing.Places.Count == 0)
        {
            return listing.Modality == Modality.Virtual ? "Online" : null;
        }

        ListingPlace place = listing.Places[0];
        return PublicPlace.Describe(place.Name, place.IsAddressPublic, place.AddressLine1, place.AddressLine2, place.Locality, place.PostalCode, place.NeighbourhoodName);
    }

    /// <summary>Stable per session, so re-importing or refreshing updates an event instead of duplicating it.</summary>
    internal static string Uid(Guid listingId, DateTimeOffset startsAt) =>
        string.Create(CultureInfo.InvariantCulture, $"{listingId:N}-{startsAt.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}@brighttime");
}

/// <summary>
/// A calendar feed (D151): the sessions of what a search or a collection finds, for a calendar app
/// to subscribe to. Each session is its own event, in UTC, with the same UID the listing's own file
/// gives it; the feed asks to be refreshed hourly.
/// </summary>
public static class FeedCalendar
{
    /// <summary>How far ahead a feed reaches.</summary>
    public const int Days = 90;

    /// <summary>How many sessions a feed holds at most, earliest first.</summary>
    public const int MaxSessions = 1000;

    /// <summary>How long one stamp lasts, so an unchanged feed keeps the same bytes for its cache's quarter hour.</summary>
    private static readonly TimeSpan StampEvery = TimeSpan.FromMinutes(15);

    public static string ToIcs(string name, IReadOnlyList<FeedSession> sessions, Func<FeedSession, Uri> pageUrl, DateTimeOffset generatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(pageUrl);

        var calendar = new Ical.Net.Calendar { ProductId = "-//BrightTime//Calendar feed//EN" };
        calendar.AddProperty("X-WR-CALNAME", name);
        calendar.AddProperty("REFRESH-INTERVAL;VALUE=DURATION", "PT1H");
        calendar.AddProperty("X-PUBLISHED-TTL", "PT1H");

        // The stamp moves only once a quarter hour, so a feed that hasn't changed has the same bytes and ETag.
        DateTimeOffset stamp = new(generatedAt.UtcTicks - (generatedAt.UtcTicks % StampEvery.Ticks), TimeSpan.Zero);
        foreach (FeedSession session in sessions)
        {
            Uri page = pageUrl(session);
            calendar.Events.Add(new CalendarEvent
            {
                Uid = ListingCalendar.Uid(session.ListingId, session.StartsAt),
                DtStamp = new CalDateTime(stamp.UtcDateTime),
                Start = new CalDateTime(session.StartsAt.UtcDateTime),
                End = new CalDateTime(session.EndsAt.UtcDateTime),
                Summary = session.Title,
                Description = $"{session.Summary}\n\n{session.OrganisationName}\n{page}",
                Location = session.Location,
                Url = page,
            });
        }

        return new CalendarSerializer().SerializeToString(calendar)
            ?? throw new InvalidOperationException("The calendar serializer returned nothing.");
    }
}

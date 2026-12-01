using System.Globalization;
using System.Security.Cryptography;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.Modules.Landscape.Supply;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Landscape.Transit;

/// <summary>A transit feed the county has: its agency, stops, the weekday its timetable holds, and its dates.</summary>
public sealed record TransitFeedRow(
    Guid Id, string Agency, int? Stops, int? Trips, DateOnly? ServiceDate, DateOnly? ValidFrom, DateOnly? ValidTo, DateTimeOffset? LoadedAt);

/// <summary>What loading a feed did.</summary>
public sealed record TransitFeedLoaded(Guid Id, string Agency, int Stops, int Trips, DateOnly ServiceDate, DateOnly? ValidTo);

/// <summary>How long a site takes from a neighbourhood's centre, on foot or by transit (with its changes).</summary>
public sealed record TravelRow(Guid SiteId, string Site, string Mode, int Minutes, int? Transfers);

/// <summary>
/// The county's transit timetables (D142): an organiser uploads an agency's GTFS zip, its stops go
/// on the map, and the afternoon of its busiest coming weekday is kept for the router. Loading
/// again for the same agency replaces it. Travel times and supply are worked out again at once.
/// </summary>
public sealed class TransitFeeds(
    LandscapeDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock, SupplyAndNeed supply, IDirectoryQueries directory)
{
    public const string Loaded = "landscape.transit.loaded";
    public const string Removed = "landscape.transit.removed";

    /// <summary>A county's GTFS zip is a few megabytes; a large city's is more than the county needs.</summary>
    public const long MaxZipBytes = 25L * 1024 * 1024;

    public async Task<Result<TransitFeedLoaded>> LoadAsync(byte[] zip, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(zip);
        if (zip.Length > MaxZipBytes)
        {
            return Result<TransitFeedLoaded>.Failure(Error.Validation("transit.too_big", "Upload a zip of up to 25 MB."));
        }

        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, tenant.TimeZone).DateTime);
        Result<GtfsFeed> read;
        using (MemoryStream stream = new(zip, writable: false))
        {
            read = GtfsReader.Read(stream, today);
        }

        if (!read.IsSuccess)
        {
            return Result<TransitFeedLoaded>.Failure(read.Error!);
        }

        GtfsFeed feed = read.Value;
        byte[] sha = SHA256.HashData(zip);
        byte[] timetable = feed.Timetable.ToBytes();
        Guid tenantId = tenant.TenantId.Value;
        Guid newId = UuidV7.NewId();
        DateTimeOffset now = clock.StoredNow();
        Guid by = actor.Value;
        int trips = feed.Timetable.Trips.Count;
        Guid id = await db.InTransactionAsync(async ct =>
        {
            List<Guid> saved = await db.Database.SqlQuery<Guid>(
                    $"""
                     insert into landscape.transit_feed (id, tenant_id, agency_name, feed_sha256, valid_from, valid_to, loaded_at, loaded_by,
                                                         service_date, timetable, stop_count, trip_count)
                     values ({newId}, {tenantId}, {feed.AgencyName}, {sha}, {feed.ValidFrom}, {feed.ValidTo}, {now}, {by},
                             {feed.ServiceDate}, {timetable}, {feed.Stops.Count}, {trips})
                     on conflict (tenant_id, agency_name) do update
                        set feed_sha256 = excluded.feed_sha256, valid_from = excluded.valid_from, valid_to = excluded.valid_to,
                            loaded_at = excluded.loaded_at, loaded_by = excluded.loaded_by, service_date = excluded.service_date,
                            timetable = excluded.timetable, stop_count = excluded.stop_count, trip_count = excluded.trip_count
                     returning id as "Value"
                     """)
                .ToListAsync(ct).ConfigureAwait(false);
            Guid feedId = saved[0];
            await db.Database.ExecuteSqlAsync($"delete from landscape.transit_stop where feed_id = {feedId}", ct).ConfigureAwait(false);
            string[] gtfs = [.. feed.Stops.Select(s => s.GtfsId)];
            string[] names = [.. feed.Stops.Select(s => s.Name)];
            double[] lon = [.. feed.Stops.Select(s => s.Longitude)];
            double[] lat = [.. feed.Stops.Select(s => s.Latitude)];
            bool?[] stepFree = [.. feed.Stops.Select(s => s.WheelchairBoarding)];
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into landscape.transit_stop (id, tenant_id, feed_id, gtfs_stop_id, name, location, is_wheelchair_boarding)
                 select gen_random_uuid(), {tenantId}, {feedId}, s.gtfs, s.name, st_setsrid(st_makepoint(s.lon, s.lat), 4326)::geography, s.step_free
                   from unnest({gtfs}::text[], {names}::text[], {lon}::float8[], {lat}::float8[], {stepFree}::boolean[]) as s(gtfs, name, lon, lat, step_free)
                 """, ct).ConfigureAwait(false);
            await audit.RecordInTransactionAsync(db, new AuditAccess
            {
                Action = Loaded,
                SubjectKind = "transit_feed",
                SubjectIds = [feedId],
                Detail = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["agency"] = feed.AgencyName,
                    ["stops"] = feed.Stops.Count.ToString(CultureInfo.InvariantCulture),
                    ["trips"] = trips.ToString(CultureInfo.InvariantCulture),
                    ["service_date"] = feed.ServiceDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                },
            }, ct).ConfigureAwait(false);
            return feedId;
        }, cancellationToken).ConfigureAwait(false);

        await supply.ComputeAsync(cancellationToken).ConfigureAwait(false);
        return Result<TransitFeedLoaded>.Success(new TransitFeedLoaded(id, feed.AgencyName, feed.Stops.Count, trips, feed.ServiceDate, feed.ValidTo));
    }

    /// <summary>The county's feeds, by agency.</summary>
    public Task<IReadOnlyList<TransitFeedRow>> FeedsAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<TransitFeedRow>>(async ct =>
            await db.Database.SqlQuery<TransitFeedRow>(
                    $"""
                     select f.id as "Id", f.agency_name as "Agency",
                            coalesce(f.stop_count, (select count(*)::int from landscape.transit_stop s where s.feed_id = f.id)) as "Stops",
                            f.trip_count as "Trips", f.service_date as "ServiceDate", f.valid_from as "ValidFrom", f.valid_to as "ValidTo",
                            f.loaded_at as "LoadedAt"
                       from landscape.transit_feed f
                      order by f.agency_name
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    /// <summary>Takes a feed away, with its stops; travel times and supply are worked out again without it.</summary>
    public async Task<Result> RemoveAsync(Guid feedId, CancellationToken cancellationToken = default)
    {
        bool gone = await db.InTransactionAsync(async ct =>
        {
            int removed = await db.Database.ExecuteSqlAsync($"delete from landscape.transit_feed where id = {feedId}", ct).ConfigureAwait(false);
            if (removed == 0)
            {
                return false;
            }

            await audit.RecordInTransactionAsync(db, new AuditAccess { Action = Removed, SubjectKind = "transit_feed", SubjectIds = [feedId] }, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        if (!gone)
        {
            return Result.Failure(Error.NotFound("transit.no_feed", "There's no such feed."));
        }

        await supply.ComputeAsync(cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>
    /// The program sites from a neighbourhood's centre, quickest first, on foot, by transit, or both
    /// (<paramref name="mode"/> null), as last worked out.
    /// </summary>
    public async Task<Result<IReadOnlyList<TravelRow>>> TravelFromAsync(Guid neighbourhood, string? mode, CancellationToken cancellationToken = default)
    {
        if (mode is not (null or "" or TravelTimes.Walk or TravelTimes.Transit))
        {
            return Result<IReadOnlyList<TravelRow>>.Failure(Error.Validation("transit.mode", "Choose walk or transit, or neither for both."));
        }

        string? only = mode is { Length: > 0 } ? mode : null;
        List<TravelTime> times = await db.InTransactionAsync(ct =>
            db.Database.SqlQuery<TravelTime>(
                    $"""
                     select origin_id as "OriginId", site_id as "SiteId", mode as "Mode", minutes::int as "Minutes", transfers::int as "Transfers"
                       from landscape.travel_time
                      where origin_kind = 'neighbourhood' and origin_id = {neighbourhood} and departure_band = {TravelTimes.Band}
                        and ({only}::text is null or mode = {only}::text)
                      order by minutes, mode, site_id
                      limit 500
                     """)
                .ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        Dictionary<Guid, string> names = times.Count == 0 ? [] : (await directory.GetSitesAsync([.. times.Select(t => t.SiteId).Distinct()], cancellationToken).ConfigureAwait(false))
            .ToDictionary(s => s.SiteId, s => s.Name);
        return Result<IReadOnlyList<TravelRow>>.Success(
            [.. times.Select(t => new TravelRow(t.SiteId, names.GetValueOrDefault(t.SiteId, ""), t.Mode, t.Minutes, t.Transfers))]);
    }
}

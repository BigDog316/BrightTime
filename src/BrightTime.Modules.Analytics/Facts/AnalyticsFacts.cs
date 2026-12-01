using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Analytics.Contracts;
using BrightTime.Modules.Analytics.Persistence;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Analytics.Facts;

/// <summary>
/// Writes the nightly facts (D144). Young people arrive as household-member ids and leave as keyed
/// pseudonyms (<see cref="IBlindIndexer"/>, so the same young person has the same key every night,
/// and nobody without the county's key can turn one back); nothing else about them is stored but an
/// age band. Each write replaces the days it covers, so running it again changes nothing.
/// </summary>
public sealed class AnalyticsFacts(AnalyticsDbContext db, ITenantContext tenant, IBlindIndexer blind, IClock clock)
{
    /// <summary>Replaces <c>participation_daily</c> and <c>participation_youth_day</c> for [<paramref name="from"/>, <paramref name="to"/>).</summary>
    public async Task<int> ReplaceParticipationAsync(DateOnly from, DateOnly to, IReadOnlyList<ParticipationInput> rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Dictionary<Guid, byte[]> keys = await KeysAsync(rows.Select(r => r.PersonId), cancellationToken).ConfigureAwait(false);

        var daily = rows
            .GroupBy(r => (r.Day, r.OrgId, r.ListingId, r.NeighbourhoodId, r.CategoryId, r.AgeBand, r.Modality))
            .Select(g => (g.Key, Youth: g.Select(r => r.PersonId).Distinct().Count(), Sessions: g.Max(r => r.Sessions),
                Minutes: g.Sum(r => (long)r.Minutes), Present: g.Sum(r => r.Present), Absent: g.Sum(r => r.Absent)))
            .ToList();
        // Served means there (D146): a day a young person was only absent isn't on the roster.
        var youth = rows
            .GroupBy(r => (r.Day, r.PersonId, r.ListingId))
            .Select(g => (First: g.First(), Present: g.Sum(r => r.Present), Minutes: g.Sum(r => r.Minutes)))
            .Where(y => y.Present > 0)
            .ToList();

        Guid tenantId = tenant.TenantId.Value;
        DateTimeOffset now = clock.StoredNow();
        DateOnly[] day = [.. daily.Select(d => d.Key.Day)];
        Guid[] org = [.. daily.Select(d => d.Key.OrgId)];
        Guid[] listing = [.. daily.Select(d => d.Key.ListingId)];
        Guid?[] hood = [.. daily.Select(d => d.Key.NeighbourhoodId)];
        Guid?[] category = [.. daily.Select(d => d.Key.CategoryId)];
        string[] band = [.. daily.Select(d => d.Key.AgeBand)];
        string[] modality = [.. daily.Select(d => d.Key.Modality)];
        int[] youthCount = [.. daily.Select(d => d.Youth)];
        int[] sessions = [.. daily.Select(d => d.Sessions)];
        long[] minutes = [.. daily.Select(d => d.Minutes)];
        int[] present = [.. daily.Select(d => d.Present)];
        int[] absent = [.. daily.Select(d => d.Absent)];

        DateOnly[] yDay = [.. youth.Select(y => y.First.Day)];
        byte[][] yKey = [.. youth.Select(y => keys[y.First.PersonId])];
        Guid[] yListing = [.. youth.Select(y => y.First.ListingId)];
        Guid[] yOrg = [.. youth.Select(y => y.First.OrgId)];
        Guid?[] yHood = [.. youth.Select(y => y.First.NeighbourhoodId)];
        Guid?[] yCategory = [.. youth.Select(y => y.First.CategoryId)];
        string[] yBand = [.. youth.Select(y => y.First.AgeBand)];
        int[] yPresent = [.. youth.Select(y => y.Present)];
        int[] yMinutes = [.. youth.Select(y => y.Minutes)];

        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync($"delete from analytics.participation_daily where activity_date >= {from} and activity_date < {to}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"delete from analytics.participation_youth_day where activity_date >= {from} and activity_date < {to}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into analytics.participation_daily (tenant_id, activity_date, org_id, listing_id, neighbourhood_id, category_term_id, age_band, modality,
                                                            youth_count, session_count, attendance_minutes, present_count, absent_count, computed_at)
                 select {tenantId}, d.day, d.org, d.listing, d.hood, d.category, d.band, d.modality, d.youth, d.sessions, d.minutes, d.present, d.absent, {now}
                   from unnest({day}::date[], {org}::uuid[], {listing}::uuid[], {hood}::uuid[], {category}::uuid[], {band}::text[], {modality}::text[],
                               {youthCount}::int[], {sessions}::int[], {minutes}::bigint[], {present}::int[], {absent}::int[])
                        as d(day, org, listing, hood, category, band, modality, youth, sessions, minutes, present, absent)
                 """, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into analytics.participation_youth_day (tenant_id, activity_date, youth_key, org_id, listing_id, neighbourhood_id, category_term_id, age_band,
                                                                present_count, attendance_minutes)
                 select {tenantId}, y.day, y.youth_key, y.org, y.listing, y.hood, y.category, y.band, y.present, y.minutes
                   from unnest({yDay}::date[], {yKey}::bytea[], {yOrg}::uuid[], {yListing}::uuid[], {yHood}::uuid[], {yCategory}::uuid[], {yBand}::text[],
                               {yPresent}::int[], {yMinutes}::int[])
                        as y(day, youth_key, org, listing, hood, category, band, present, minutes)
                 """, ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return daily.Count;
    }

    /// <summary>
    /// Replaces <c>seat_utilisation_daily</c> and <c>demand_gap_daily</c> for <paramref name="asOf"/>.
    /// Demand is written at one grain per dimension (each neighbourhood, each category, each age band)
    /// and once for the county, so a distinct count of who is waiting is exact for each.
    /// </summary>
    public async Task<int> ReplaceSeatsAsync(DateOnly asOf, IReadOnlyList<SeatInput> seats, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(seats);
        Guid tenantId = tenant.TenantId.Value;
        DateTimeOffset now = clock.StoredNow();

        Guid[] listing = [.. seats.Select(s => s.ListingId)];
        Guid[] org = [.. seats.Select(s => s.OrgId)];
        Guid?[] hood = [.. seats.Select(s => s.NeighbourhoodId)];
        Guid?[] category = [.. seats.Select(s => s.CategoryId)];
        int[] capacity = [.. seats.Select(s => s.Capacity)];
        int[] filled = [.. seats.Select(s => s.Filled)];
        int[] waiting = [.. seats.Select(s => s.Waiting.Count)];

        List<(Guid? Hood, Guid? Category, string? Band, int Waitlisted, int Unfilled)> demand = [];
        static int Unfilled(IEnumerable<SeatInput> s) => s.Sum(x => Math.Max(0, x.Capacity - x.Filled));
        static int Waiting(IEnumerable<SeatInput> s) => s.SelectMany(x => x.Waiting).Select(w => w.PersonId).Distinct().Count();
        demand.Add((null, null, null, Waiting(seats), Unfilled(seats)));
        foreach (IGrouping<Guid, SeatInput> g in seats.Where(s => s.NeighbourhoodId is not null).GroupBy(s => s.NeighbourhoodId!.Value))
        {
            demand.Add((g.Key, null, null, Waiting(g), Unfilled(g)));
        }

        foreach (IGrouping<Guid, SeatInput> g in seats.Where(s => s.CategoryId is not null).GroupBy(s => s.CategoryId!.Value))
        {
            demand.Add((null, g.Key, null, Waiting(g), Unfilled(g)));
        }

        foreach (IGrouping<string, WaitingInput> g in seats.SelectMany(s => s.Waiting).GroupBy(w => w.AgeBand, StringComparer.Ordinal))
        {
            demand.Add((null, null, g.Key, g.Select(w => w.PersonId).Distinct().Count(), 0));
        }

        Guid?[] dHood = [.. demand.Select(d => d.Hood)];
        Guid?[] dCategory = [.. demand.Select(d => d.Category)];
        string?[] dBand = [.. demand.Select(d => d.Band)];
        int[] dWaitlisted = [.. demand.Select(d => d.Waitlisted)];
        int[] dUnfilled = [.. demand.Select(d => d.Unfilled)];

        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync($"delete from analytics.seat_utilisation_daily where as_of_date = {asOf}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync($"delete from analytics.demand_gap_daily where as_of_date = {asOf}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into analytics.seat_utilisation_daily (tenant_id, as_of_date, listing_id, org_id, neighbourhood_id, category_term_id,
                                                               capacity, seats_filled, waitlist_depth, computed_at)
                 select {tenantId}, {asOf}, s.listing, s.org, s.hood, s.category, s.capacity, s.filled, s.waiting, {now}
                   from unnest({listing}::uuid[], {org}::uuid[], {hood}::uuid[], {category}::uuid[], {capacity}::int[], {filled}::int[], {waiting}::int[])
                        as s(listing, org, hood, category, capacity, filled, waiting)
                 """, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into analytics.demand_gap_daily (tenant_id, as_of_date, neighbourhood_id, category_term_id, age_band, waitlisted_youth, unfilled_seats)
                 select {tenantId}, {asOf}, d.hood, d.category, d.band, d.waitlisted, d.unfilled
                   from unnest({dHood}::uuid[], {dCategory}::uuid[], {dBand}::text[], {dWaitlisted}::int[], {dUnfilled}::int[])
                        as d(hood, category, band, waitlisted, unfilled)
                 """, ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return seats.Count;
    }

    /// <summary>Whether any participation has been rolled up yet: the first run looks back a year.</summary>
    public Task<bool> HasParticipationAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(ct => db.Database.SqlQuery<bool>($"select exists (select 1 from analytics.participation_daily) as \"Value\"").SingleAsync(ct), cancellationToken);

    private async Task<Dictionary<Guid, byte[]>> KeysAsync(IEnumerable<Guid> people, CancellationToken ct)
    {
        Dictionary<Guid, byte[]> keys = [];
        foreach (Guid person in people.Distinct())
        {
            keys[person] = await blind.ComputeAsync(tenant.TenantId, $"analytics-youth:{person:N}", ct).ConfigureAwait(false);
        }

        return keys;
    }
}

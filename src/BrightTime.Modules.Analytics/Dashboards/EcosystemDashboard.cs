using BrightTime.Abstractions.Reporting;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Analytics.Contracts;
using BrightTime.Modules.Analytics.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Analytics.Dashboards;

/// <summary>
/// One line of the ecosystem dashboard: a neighbourhood, age band or category (its key, empty when
/// not known, and its name). Counts of people are null where hidden as small; seats are for the
/// latest day, and not broken down by age.
/// </summary>
public sealed record DashboardRow(
    string Key, string Name, long? YouthServed, long? Present, long Sessions, long? Capacity, long? Filled, long? Waitlisted, long? Unfilled);

/// <summary>
/// The county's ecosystem dashboard (D144) for the last <see cref="Days"/> days, broken down by
/// <see cref="By"/>: young people served (distinct over the whole period), attendances, meetings
/// held, and today's seats and waitlists, with what was hidden and why.
/// </summary>
public sealed record DashboardView(
    int Days, string By, DateOnly From, DateOnly To, DateTimeOffset? RolledUpAt, DashboardRow Totals, IReadOnlyList<DashboardRow> Rows,
    SuppressionSummary Suppression, int ParticipationThreshold, int DemandThreshold);

/// <summary>A count for one key.</summary>
public sealed record KeyedCount(string Key, long Count);

/// <summary>Seats for one key.</summary>
public sealed record KeyedSeats(string Key, long Capacity, long Filled);

/// <summary>Demand for one key.</summary>
public sealed record KeyedDemand(string Key, long Waitlisted, long Unfilled);

/// <summary>
/// Reads the ecosystem dashboard from the facts, and hides small counts before anything leaves
/// the module: every count of people goes through <see cref="SmallCells"/> at the county's threshold
/// for its family (participation, attendance, demand), with complementary suppression against the
/// county's total. Unfilled seats are shown only where the filled seats are, or one would give
/// the other away.
/// </summary>
public sealed class EcosystemDashboard(AnalyticsDbContext db, ITenantContext tenant, IClock clock, IGeographyQueries geography, ITaxonomyQueries taxonomy)
{
    public static readonly int[] Periods = [30, 90, 365];

    /// <summary>The county's dashboard, by neighbourhood (unless asked otherwise), age band or category.</summary>
    public Task<Result<DashboardView>> ReadAsync(int? days, string? by, string locale, CancellationToken cancellationToken = default) =>
        ReadAsync(null, days, by is { Length: > 0 } ? by : AnalyticsDimensions.Neighbourhood, AnalyticsDimensions.All,
            "Break it down by neighbourhood, age band or category.", locale, cancellationToken);

    /// <summary>
    /// One organisation's dashboard (D145), by listing (unless asked otherwise) or age band: the same
    /// facts and the same suppression, its own programs only. Who is waiting is counted per listing
    /// (a young person waiting for two of its listings counts in each), since demand is kept by place,
    /// not by organisation. Listing names are left to the host, which can see listings.
    /// </summary>
    public Task<Result<DashboardView>> ReadForOrganisationAsync(Guid orgId, int? days, string? by, string locale, CancellationToken cancellationToken = default) =>
        ReadAsync(orgId, days, by is { Length: > 0 } ? by : AnalyticsDimensions.Listing, AnalyticsDimensions.Provider,
            "Break it down by listing or age band.", locale, cancellationToken);

    private async Task<Result<DashboardView>> ReadAsync(
        Guid? org, int? days, string dimension, string[] allowed, string allowedMessage, string locale, CancellationToken cancellationToken)
    {
        int period = days ?? 30;
        if (!Periods.Contains(period))
        {
            return Result<DashboardView>.Failure(Error.Validation("dashboard.period", "Choose the last 30, 90 or 365 days."));
        }

        if (!allowed.Contains(dimension, StringComparer.Ordinal))
        {
            return Result<DashboardView>.Failure(Error.Validation("dashboard.by", allowedMessage));
        }

        DateOnly to = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, tenant.TimeZone).DateTime);
        DateOnly from = to.AddDays(-period);
        Guid tenantId = tenant.TenantId.Value;
        bool byAge = dimension == AnalyticsDimensions.AgeBand;

        DashboardFacts facts = await db.InTransactionAsync(async ct =>
        {
            List<KeyedCount> youth = await db.Database.SqlQuery<KeyedCount>(
                    $"""
                     select coalesce(case {dimension} when 'neighbourhood' then neighbourhood_id::text when 'age_band' then age_band when 'listing' then listing_id::text else category_term_id::text end, '') as "Key",
                            count(distinct youth_key)::bigint as "Count"
                       from analytics.participation_youth_day
                      where activity_date >= {from} and activity_date < {to} and ({org}::uuid is null or org_id = {org}::uuid)
                      group by 1
                     """).ToListAsync(ct).ConfigureAwait(false);
            long youthTotal = await db.Database.SqlQuery<long>(
                    $"select count(distinct youth_key)::bigint as \"Value\" from analytics.participation_youth_day where activity_date >= {from} and activity_date < {to} and ({org}::uuid is null or org_id = {org}::uuid)")
                .SingleAsync(ct).ConfigureAwait(false);
            List<KeyedCount> present = await db.Database.SqlQuery<KeyedCount>(
                    $"""
                     select coalesce(case {dimension} when 'neighbourhood' then neighbourhood_id::text when 'age_band' then age_band when 'listing' then listing_id::text else category_term_id::text end, '') as "Key",
                            sum(present_count)::bigint as "Count"
                       from analytics.participation_daily
                      where activity_date >= {from} and activity_date < {to} and ({org}::uuid is null or org_id = {org}::uuid)
                      group by 1
                     """).ToListAsync(ct).ConfigureAwait(false);

            // A listing's meetings are the same for every slice of its day: counted once per listing and day.
            List<KeyedCount> sessions = await db.Database.SqlQuery<KeyedCount>(
                    $"""
                     select k as "Key", sum(s)::bigint as "Count"
                       from (select coalesce(case {dimension} when 'neighbourhood' then neighbourhood_id::text when 'age_band' then age_band when 'listing' then listing_id::text else category_term_id::text end, '') as k,
                                    listing_id, activity_date, max(session_count) as s
                               from analytics.participation_daily
                              where activity_date >= {from} and activity_date < {to} and ({org}::uuid is null or org_id = {org}::uuid)
                              group by 1, 2, 3) x
                      group by k
                     """).ToListAsync(ct).ConfigureAwait(false);
            long sessionTotal = await db.Database.SqlQuery<long>(
                    $"""
                     select coalesce(sum(s), 0)::bigint as "Value"
                       from (select listing_id, activity_date, max(session_count) as s from analytics.participation_daily
                              where activity_date >= {from} and activity_date < {to} and ({org}::uuid is null or org_id = {org}::uuid) group by 1, 2) x
                     """).SingleAsync(ct).ConfigureAwait(false);

            List<DateOnly> latest = await db.Database.SqlQuery<DateOnly>(
                    $"select as_of_date as \"Value\" from analytics.seat_utilisation_daily order by as_of_date desc limit 1").ToListAsync(ct).ConfigureAwait(false);
            List<KeyedSeats> seats = [];
            List<KeyedDemand> demand = [];
            KeyedDemand? demandTotal = null;
            if (latest.Count > 0)
            {
                DateOnly day = latest[0];
                seats = await db.Database.SqlQuery<KeyedSeats>(
                        $"""
                         select coalesce(case {dimension} when 'neighbourhood' then neighbourhood_id::text when 'listing' then listing_id::text else category_term_id::text end, '') as "Key",
                                sum(capacity)::bigint as "Capacity", sum(seats_filled)::bigint as "Filled"
                           from analytics.seat_utilisation_daily
                          where as_of_date = {day} and ({org}::uuid is null or org_id = {org}::uuid)
                          group by 1
                         """).ToListAsync(ct).ConfigureAwait(false);
                if (org is not null)
                {
                    demand = byAge ? [] : await db.Database.SqlQuery<KeyedDemand>(
                            $"""
                             select listing_id::text as "Key", sum(waitlist_depth)::bigint as "Waitlisted",
                                    sum(greatest(capacity - seats_filled, 0))::bigint as "Unfilled"
                               from analytics.seat_utilisation_daily
                              where as_of_date = {day} and org_id = {org}::uuid
                              group by 1
                             """).ToListAsync(ct).ConfigureAwait(false);
                    demandTotal = await db.Database.SqlQuery<KeyedDemand>(
                            $"""
                             select '' as "Key", coalesce(sum(waitlist_depth), 0)::bigint as "Waitlisted",
                                    coalesce(sum(greatest(capacity - seats_filled, 0)), 0)::bigint as "Unfilled"
                               from analytics.seat_utilisation_daily
                              where as_of_date = {day} and org_id = {org}::uuid
                             """).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    demand = await db.Database.SqlQuery<KeyedDemand>(
                            $"""
                             select coalesce(case {dimension} when 'neighbourhood' then neighbourhood_id::text when 'age_band' then age_band else category_term_id::text end, '') as "Key",
                                    waitlisted_youth::bigint as "Waitlisted", unfilled_seats::bigint as "Unfilled"
                               from analytics.demand_gap_daily
                              where as_of_date = {day}
                                and case {dimension} when 'neighbourhood' then neighbourhood_id is not null and category_term_id is null and age_band is null
                                                     when 'age_band' then age_band is not null
                                                     else category_term_id is not null end
                             """).ToListAsync(ct).ConfigureAwait(false);
                    demandTotal = await db.Database.SqlQuery<KeyedDemand>(
                            $"""
                             select '' as "Key", waitlisted_youth::bigint as "Waitlisted", unfilled_seats::bigint as "Unfilled"
                               from analytics.demand_gap_daily
                              where as_of_date = {day} and neighbourhood_id is null and category_term_id is null and age_band is null
                             """).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                }
            }

            List<DateTimeOffset> at = await db.Database.SqlQuery<DateTimeOffset>(
                    $"select computed_at as \"Value\" from analytics.seat_utilisation_daily order by computed_at desc limit 1").ToListAsync(ct).ConfigureAwait(false);
            int participation = await ThresholdAsync(tenantId, "participation", ct).ConfigureAwait(false);
            int attendance = await ThresholdAsync(tenantId, "attendance", ct).ConfigureAwait(false);
            int demandThreshold = await ThresholdAsync(tenantId, "demand", ct).ConfigureAwait(false);
            return new DashboardFacts(youth, youthTotal, present, sessions, sessionTotal, seats, demand, demandTotal, at.Count > 0 ? at[0] : null,
                participation, attendance, demandThreshold);
        }, cancellationToken).ConfigureAwait(false);

        // Every key any figure has, in a stable order: age bands in band order, the rest by name.
        List<string> keys = [.. facts.Youth.Select(y => y.Key).Concat(facts.Present.Select(p => p.Key)).Concat(facts.Sessions.Select(s => s.Key))
            .Concat(byAge ? [] : facts.Seats.Select(s => s.Key)).Concat(facts.Demand.Select(d => d.Key)).Distinct(StringComparer.Ordinal)];
        Dictionary<string, string> names = await NamesAsync(dimension, keys, locale, cancellationToken).ConfigureAwait(false);
        keys = byAge
            ? [.. keys.OrderBy(k => Array.IndexOf(AnalyticsAgeBands.All, k) is var i && i < 0 ? int.MaxValue : i)]
            : [.. keys.OrderBy(k => k.Length == 0).ThenBy(k => names.GetValueOrDefault(k, k), StringComparer.CurrentCulture)];

        long Of(IEnumerable<KeyedCount> list, string key) => list.FirstOrDefault(x => x.Key == key)?.Count ?? 0;
        KeyedSeats? SeatsOf(string key) => facts.Seats.FirstOrDefault(x => x.Key == key);
        KeyedDemand? DemandOf(string key) => facts.Demand.FirstOrDefault(x => x.Key == key);

        (long?[] youth, long? youthTotal, int youthHidden) = SmallCells.Column([.. keys.Select(k => Of(facts.Youth, k))], facts.YouthTotal, facts.Participation);
        (long?[] present, long? presentTotal, int presentHidden) = SmallCells.Column([.. keys.Select(k => Of(facts.Present, k))], facts.Present.Sum(p => p.Count), facts.Attendance);
        (long?[] filled, long? filledTotal, int filledHidden) = byAge
            ? (new long?[keys.Count], null, 0)
            : SmallCells.Column([.. keys.Select(k => SeatsOf(k)?.Filled ?? 0)], facts.Seats.Sum(s => s.Filled), facts.Participation);
        (long?[] waitlisted, long? waitlistedTotal, int waitlistedHidden) =
            SmallCells.Column([.. keys.Select(k => DemandOf(k)?.Waitlisted ?? 0)], facts.DemandTotal?.Waitlisted ?? 0, facts.DemandThreshold);

        List<DashboardRow> rows = [];
        for (int i = 0; i < keys.Count; i++)
        {
            string k = keys[i];
            KeyedSeats? s = byAge ? null : SeatsOf(k);
            long? capacity = byAge ? null : s?.Capacity ?? 0;
            long? shownFilled = byAge ? null : filled[i];
            long? unfilled = byAge || shownFilled is null ? null : DemandOf(k)?.Unfilled ?? Math.Max(0, (capacity ?? 0) - (s?.Filled ?? 0));
            rows.Add(new DashboardRow(k, names.GetValueOrDefault(k, k), youth[i], present[i], Of(facts.Sessions, k), capacity, shownFilled, waitlisted[i], unfilled));
        }

        long capacityTotal = facts.Seats.Sum(s => s.Capacity);
        DashboardRow totals = new("", "", youthTotal, presentTotal, facts.SessionTotal, byAge ? null : capacityTotal, byAge ? null : filledTotal, waitlistedTotal,
            byAge || filledTotal is null ? null : facts.DemandTotal?.Unfilled ?? 0);
        SuppressionSummary summary = new(facts.Participation, youthHidden + presentHidden + filledHidden + waitlistedHidden, true, "analytics");
        return Result<DashboardView>.Success(new DashboardView(period, dimension, from, to, facts.RolledUpAt, totals, rows, summary, facts.Participation, facts.DemandThreshold));
    }

    /// <summary>The organisations with anything to show: young people in the last year, or seats now (D147).</summary>
    public Task<IReadOnlyList<Guid>> OrganisationsAsync(CancellationToken cancellationToken = default)
    {
        DateOnly since = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, tenant.TimeZone).DateTime).AddDays(-365);
        return db.InTransactionAsync<IReadOnlyList<Guid>>(async ct =>
            await db.Database.SqlQuery<Guid>(
                    $"""
                     select org_id as "Value" from analytics.participation_youth_day where activity_date >= {since} and org_id is not null
                     union
                     select org_id from analytics.seat_utilisation_daily
                      where as_of_date = (select max(as_of_date) from analytics.seat_utilisation_daily)
                     """).ToListAsync(ct).ConfigureAwait(false), cancellationToken);
    }

    private async Task<Dictionary<string, string>> NamesAsync(string dimension, List<string> keys, string locale, CancellationToken ct)
    {
        List<Guid> ids = [.. keys.Select(k => Guid.TryParse(k, out Guid g) ? g : Guid.Empty).Where(g => g != Guid.Empty)];
        if (dimension == AnalyticsDimensions.Neighbourhood && ids.Count > 0)
        {
            return (await geography.GetNeighbourhoodNamesAsync(ids, locale, ct).ConfigureAwait(false))
                .ToDictionary(n => n.Key.ToString(), n => n.Value, StringComparer.Ordinal);
        }

        if (dimension == AnalyticsDimensions.Category && ids.Count > 0)
        {
            return (await taxonomy.GetTermsAsync(ids, locale, ct).ConfigureAwait(false))
                .ToDictionary(t => t.Id.ToString(), t => t.Name ?? t.Code, StringComparer.Ordinal);
        }

        return [];
    }

    private async Task<int> ThresholdAsync(Guid tenantId, string family, CancellationToken ct)
    {
        List<short> found = await db.Database.SqlQuery<short>($"select analytics.min_cell({tenantId}, {family}) as \"Value\"").ToListAsync(ct).ConfigureAwait(false);
        return found.Count == 0 ? 10 : Math.Max((int)found[0], 5);
    }

    private sealed record DashboardFacts(
        List<KeyedCount> Youth, long YouthTotal, List<KeyedCount> Present, List<KeyedCount> Sessions, long SessionTotal,
        List<KeyedSeats> Seats, List<KeyedDemand> Demand, KeyedDemand? DemandTotal, DateTimeOffset? RolledUpAt,
        int Participation, int Attendance, int DemandThreshold);
}

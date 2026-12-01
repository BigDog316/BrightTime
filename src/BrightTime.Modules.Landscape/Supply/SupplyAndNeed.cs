using System.Globalization;
using System.Text.Json;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Landscape.Assets;
using BrightTime.Modules.Landscape.Contracts;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.Modules.Landscape.Transit;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Landscape.Supply;

/// <summary>What a census load did: the neighbourhoods and rows written, or why nothing was.</summary>
public sealed record CensusLoaded(int Neighbourhoods, int Rows, IReadOnlyList<ImportProblem> Problems);

/// <summary>A year of population figures the county has loaded, from one source.</summary>
public sealed record CensusVintage(int Year, string Source, int Neighbourhoods, DateTimeOffset LoadedAt);

/// <summary>
/// One neighbourhood's supply against need, for one age band (and category, or all): its young
/// people (with the census's margin of error, and the year), the programs running there, their
/// seats, the free ones, seats per 1,000, and the middle of their lowest prices; and the seats
/// reachable from its centre within 45 minutes on foot or by transit, wherever they are (D142),
/// null when it has no centre.
/// </summary>
public sealed record SupplyRow(
    Guid NeighbourhoodId, string Name, int? Population, int? MarginOfError, int? Vintage,
    int Programs, int Seats, int FreeSeats, decimal? SeatsPer1000, int? MedianCostCents,
    int? ReachableSeats, decimal? ReachablePer1000);

/// <summary>A category with programs running somewhere, to filter by.</summary>
public sealed record SupplyCategory(Guid Id, string Name);

/// <summary>The county as a whole: its young people where every neighbourhood has a figure, and seats.</summary>
public sealed record SupplyTotals(int? Population, int Seats, int FreeSeats, decimal? SeatsPer1000);

/// <summary>Supply against need on the day it was last worked out (null when it never has been).</summary>
public sealed record SupplyView(
    DateOnly? AsOf, DateTimeOffset? ComputedAt, string AgeBand, Guid? Category, IReadOnlyList<SupplyRow> Rows,
    IReadOnlyList<SupplyCategory> Categories, SupplyTotals Totals, int Window);

/// <summary>One computed <c>supply_metric</c> row.</summary>
public sealed record SupplyMetric(
    Guid NeighbourhoodId, string AgeBand, Guid? CategoryId, int Programs, int Seats, int FreeSeats,
    int? Population, decimal? SeatsPer1000, int? MedianCostCents, int? ReachableSeats, decimal? ReachablePer1000);

/// <summary>A neighbourhood's desert score, its rank in the county (1 is most of a desert), and what it's made of.</summary>
public sealed record DesertRow(Guid NeighbourhoodId, string Name, decimal Score, int Rank, DesertBreakdown Breakdown);

/// <summary>
/// The desert scores for a band on the day last worked out (D143), the neighbourhoods with no
/// population figure (so no score) named apart, and the published weights.
/// </summary>
public sealed record DesertView(DateOnly? AsOf, string AgeBand, IReadOnlyList<DesertRow> Rows, IReadOnlyList<string> Unscored, IReadOnlyDictionary<string, int> Weights);

/// <summary>An <c>opportunity_desert</c> row as read.</summary>
public sealed record StoredDesert(Guid NeighbourhoodId, decimal Score, int? Rank, string Drivers);

/// <summary>A neighbourhood's population in one band, from its latest year.</summary>
public sealed record CensusFigure(Guid NeighbourhoodId, string AgeBand, int Population, int? MarginOfError, int Vintage);

/// <summary>
/// Supply against need (D141, M7): the county loads how many young people live in each
/// neighbourhood, and each night the programs running there are counted against them.
/// </summary>
/// <remarks>
/// <para>
/// <b>Need</b> is <c>census_denominator</c>: a CSV by neighbourhood code of the census's school-age
/// bands (5 to 9, 10 to 14, 15 to 17), with margins of error, for a year and a source. 5 to 17 is
/// worked out as their sum, its margin as the root of the sum of their squares (the Census Bureau's
/// approximation), unless the file gives it. A load replaces that year's figures for the
/// neighbourhoods in it, all or nothing; the latest year a neighbourhood has is the one used.
/// </para>
/// <para>
/// <b>Supply</b> is <c>supply_metric</c>, worked out for the county's today: published in-person
/// (or hybrid) programs with a meeting in the next <see cref="WindowDays"/> days, at a site in the
/// neighbourhood, counted in every band their ages overlap (no ages, every band). Seats are listed
/// capacity split evenly across a program's sites; a program with no capacity counts as a program
/// but not seats. A row for every neighbourhood and band, and one per category with programs.
/// Programs aren't people, so nothing here is suppressed.
/// </para>
/// </remarks>
public sealed class SupplyAndNeed(
    LandscapeDbContext db,
    ITenantContext tenant,
    AuditTrail audit,
    IClock clock,
    IGeographyQueries geography,
    ITaxonomyQueries taxonomy,
    ISupplyQueries supply)
{
    public const string CensusLoadedAction = "landscape.census.loaded";

    /// <summary>How far ahead a program's meetings count it as running.</summary>
    public const int WindowDays = 90;

    public const int MaxCensusRows = 5000;

    /// <summary>How far back survey responses count towards the barriers driver.</summary>
    public const int BarrierYears = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string[] Required = ["neighbourhood", "age_band", "population"];

    // ---- need ----------------------------------------------------------------------------------

    /// <summary>
    /// Loads a CSV of populations (<c>neighbourhood</c>, <c>age_band</c>, <c>population</c>, and
    /// <c>margin_of_error</c> if there is one) for <paramref name="vintage"/> from
    /// <paramref name="source"/>. Every row must be good, or nothing is loaded and each bad line
    /// is named; then supply is worked out again.
    /// </summary>
    public async Task<Result<CensusLoaded>> LoadCensusAsync(string? csv, int? vintage, string? source, UserId actor, CancellationToken cancellationToken = default)
    {
        int thisYear = TimeZoneInfo.ConvertTime(clock.UtcNow, tenant.TimeZone).Year;
        if (vintage is not { } year || year < 1990 || year > thisYear)
        {
            return Result<CensusLoaded>.Failure(Error.Validation("census.vintage", $"Give the year the figures are for, 1990 to {thisYear}."));
        }

        if (source is null || !CensusSources.Loadable.Contains(source, StringComparer.Ordinal))
        {
            return Result<CensusLoaded>.Failure(Error.Validation("census.source", "Say where the figures come from."));
        }

        IReadOnlyList<IReadOnlyList<string>> lines = AssetCsv.Parse(csv ?? "");
        if (lines.Count < 2)
        {
            return Result<CensusLoaded>.Failure(Error.Validation("census.import_empty", "The file needs a header row and at least one row of figures."));
        }

        if (lines.Count - 1 > MaxCensusRows)
        {
            return Result<CensusLoaded>.Failure(Error.Validation("census.import_size", $"Load up to {MaxCensusRows} rows at a time."));
        }

        Dictionary<string, int> columns = lines[0].Select((h, i) => (Name: h.Trim().ToLowerInvariant(), i))
            .GroupBy(c => c.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
        if (!Required.All(columns.ContainsKey))
        {
            return Result<CensusLoaded>.Failure(Error.Validation("census.import_header", "The header needs neighbourhood, age_band and population."));
        }

        Dictionary<string, Guid> codes = (await geography.GetNeighbourhoodListAsync("en", cancellationToken).ConfigureAwait(false))
            .ToDictionary(n => n.Code, n => n.Id, StringComparer.OrdinalIgnoreCase);
        Dictionary<(Guid, string), (int Population, int? Margin)> figures = [];
        List<ImportProblem> problems = [];
        for (int i = 1; i < lines.Count; i++)
        {
            IReadOnlyList<string> row = lines[i];
            string? Cell(string name) => columns.TryGetValue(name, out int at) && at < row.Count && row[at].Trim() is { Length: > 0 } v ? v : null;
            int line = i + 1;
            if (Cell("neighbourhood") is not { } code || !codes.TryGetValue(code, out Guid hood))
            {
                problems.Add(new ImportProblem(line, "census.import_neighbourhood"));
                continue;
            }

            if (Cell("age_band") is not { } band || !SupplyAgeBands.All.Contains(band, StringComparer.Ordinal))
            {
                problems.Add(new ImportProblem(line, "census.import_band"));
                continue;
            }

            if (!int.TryParse(Cell("population"), NumberStyles.None, CultureInfo.InvariantCulture, out int population))
            {
                problems.Add(new ImportProblem(line, "census.import_population"));
                continue;
            }

            int? margin = null;
            if (Cell("margin_of_error") is { } m)
            {
                if (!int.TryParse(m, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                {
                    problems.Add(new ImportProblem(line, "census.import_margin"));
                    continue;
                }

                margin = parsed;
            }

            if (!figures.TryAdd((hood, band), (population, margin)))
            {
                problems.Add(new ImportProblem(line, "census.import_duplicate"));
            }
        }

        if (problems.Count > 0)
        {
            return Result<CensusLoaded>.Success(new CensusLoaded(0, 0, problems));
        }

        // 5 to 17 from its parts, where the file has all three and not it.
        foreach (Guid hood in figures.Keys.Select(k => k.Item1).Distinct().ToList())
        {
            if (figures.ContainsKey((hood, SupplyAgeBands.SchoolAge)))
            {
                continue;
            }

            List<(int Population, int? Margin)> parts = [.. SupplyAgeBands.Parts
                .Where(b => figures.ContainsKey((hood, b))).Select(b => figures[(hood, b)])];
            if (parts.Count == SupplyAgeBands.Parts.Length)
            {
                int? margin = parts.All(p => p.Margin is not null)
                    ? (int)Math.Round(Math.Sqrt(parts.Sum(p => (double)p.Margin!.Value * p.Margin!.Value)), MidpointRounding.AwayFromZero)
                    : null;
                figures[(hood, SupplyAgeBands.SchoolAge)] = (parts.Sum(p => p.Population), margin);
            }
        }

        Guid tenantId = tenant.TenantId.Value;
        Guid[] hoods = [.. figures.Keys.Select(k => k.Item1).Distinct()];
        Guid[] rowHoods = [.. figures.Keys.Select(k => k.Item1)];
        string[] rowBands = [.. figures.Keys.Select(k => k.Item2)];
        int[] rowPopulations = [.. figures.Values.Select(v => v.Population)];
        int?[] rowMargins = [.. figures.Values.Select(v => v.Margin)];
        short shortYear = (short)year;
        Guid by = actor.Value;
        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync(
                $"delete from landscape.census_denominator where vintage_year = {shortYear} and neighbourhood_id = any({hoods})", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into landscape.census_denominator (tenant_id, neighbourhood_id, vintage_year, age_band, population, margin_of_error, source, loaded_by)
                 select {tenantId}, f.hood, {shortYear}, f.band, f.population, f.margin, {source}, {by}
                   from unnest({rowHoods}::uuid[], {rowBands}::text[], {rowPopulations}::int[], {rowMargins}::int[]) as f(hood, band, population, margin)
                 """, ct).ConfigureAwait(false);
            await audit.RecordInTransactionAsync(db, new AuditAccess
            {
                Action = CensusLoadedAction,
                SubjectKind = "census",
                SubjectIds = [],
                Detail = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["year"] = year.ToString(CultureInfo.InvariantCulture),
                    ["source"] = source,
                    ["neighbourhoods"] = hoods.Length.ToString(CultureInfo.InvariantCulture),
                    ["rows"] = figures.Count.ToString(CultureInfo.InvariantCulture),
                },
            }, ct).ConfigureAwait(false);
            return figures.Count;
        }, cancellationToken).ConfigureAwait(false);

        await ComputeAsync(cancellationToken).ConfigureAwait(false);
        return Result<CensusLoaded>.Success(new CensusLoaded(hoods.Length, figures.Count, []));
    }

    /// <summary>The years loaded, newest first, by source.</summary>
    public Task<IReadOnlyList<CensusVintage>> CensusAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<CensusVintage>>(async ct =>
            await db.Database.SqlQuery<CensusVintage>(
                    $"""
                     select vintage_year::int as "Year", source as "Source", count(distinct neighbourhood_id)::int as "Neighbourhoods",
                            max(loaded_at) as "LoadedAt"
                       from landscape.census_denominator
                      group by vintage_year, source
                      order by vintage_year desc, source
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    /// <summary>Each neighbourhood's population in each band, from the latest year it has.</summary>
    private async Task<List<CensusFigure>> FiguresAsync(CancellationToken ct) =>
        await db.Database.SqlQuery<CensusFigure>(
                $"""
                 select distinct on (neighbourhood_id, age_band)
                        neighbourhood_id as "NeighbourhoodId", age_band as "AgeBand", population as "Population",
                        margin_of_error as "MarginOfError", vintage_year::int as "Vintage"
                   from landscape.census_denominator
                  order by neighbourhood_id, age_band, vintage_year desc
                 """)
            .ToListAsync(ct).ConfigureAwait(false);

    // ---- supply --------------------------------------------------------------------------------

    /// <summary>
    /// Works out supply against need for the county's today, replacing any rows already worked out
    /// for it; returns how many rows were written.
    /// </summary>
    public async Task<int> ComputeAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.UtcNow;
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tenant.TimeZone).DateTime);
        IReadOnlyList<SupplyProgram> programs = await supply.RunningAsync(now, now.AddDays(WindowDays), cancellationToken).ConfigureAwait(false);
        IReadOnlyList<NeighbourhoodEntry> hoods = await geography.GetNeighbourhoodListAsync("en", cancellationToken).ConfigureAwait(false);

        // Travel (D142): from each neighbourhood's centre to each program site, a site placed only at
        // its neighbourhood taken to be at that centre; by transit over every timetable loaded.
        Dictionary<Guid, TravelPlace> centres = (await geography.GetNeighbourhoodsAsync("en", cancellationToken).ConfigureAwait(false))
            .ToDictionary(n => n.Id, n => new TravelPlace(n.Id, n.CentroidLongitude, n.CentroidLatitude));
        List<TravelPlace> sites = [.. programs.GroupBy(p => p.SiteId).Select(g => g.First())
            .Select(p => p.Longitude is { } lon && p.Latitude is { } lat ? new TravelPlace(p.SiteId, lon, lat)
                : p.NeighbourhoodId is { } h && centres.TryGetValue(h, out TravelPlace? c) ? c with { Id = p.SiteId } : null)
            .OfType<TravelPlace>()];
        List<byte[]> timetables = await db.InTransactionAsync(ct =>
            db.Database.SqlQuery<byte[]>($"select timetable as \"Value\" from landscape.transit_feed where timetable is not null order by id").ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        TransitNetwork? network = timetables.Count == 0 ? null : TransitNetwork.Build(timetables.Select(TransitTimetable.FromBytes));
        IReadOnlyList<TravelTime> travel = TravelTimes.Compute(network, [.. centres.Values], sites);
        Dictionary<(Guid Origin, Guid Site), int> quickest = TravelTimes.Quickest(travel);

        Guid tenantId = tenant.TenantId.Value;
        DateTimeOffset computed = clock.StoredNow();
        return await db.InTransactionAsync(async ct =>
        {
            // One working-out at a time per county: the nightly job and an organiser's button can meet.
            await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtextextended('landscape.supply:' || {tenantId}::text, 0))", ct).ConfigureAwait(false);
            await SaveTravelAsync(tenantId, travel, computed, ct).ConfigureAwait(false);
            List<CensusFigure> figures = await FiguresAsync(ct).ConfigureAwait(false);
            IReadOnlyList<SupplyMetric> rows = SupplyMath.Rows(hoods.Select(h => h.Id), programs, figures, quickest, centres.Keys.ToHashSet());

            await db.Database.ExecuteSqlAsync($"delete from landscape.supply_metric where as_of_date = {today}", ct).ConfigureAwait(false);
            Guid[] hood = [.. rows.Select(r => r.NeighbourhoodId)];
            string[] band = [.. rows.Select(r => r.AgeBand)];
            Guid?[] category = [.. rows.Select(r => r.CategoryId)];
            int[] count = [.. rows.Select(r => r.Programs)];
            int[] seats = [.. rows.Select(r => r.Seats)];
            int[] free = [.. rows.Select(r => r.FreeSeats)];
            int?[] population = [.. rows.Select(r => r.Population)];
            decimal?[] per1000 = [.. rows.Select(r => r.SeatsPer1000)];
            int?[] median = [.. rows.Select(r => r.MedianCostCents)];
            int?[] reachable = [.. rows.Select(r => r.ReachableSeats)];
            decimal?[] reachablePer1000 = [.. rows.Select(r => r.ReachablePer1000)];
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into landscape.supply_metric (tenant_id, neighbourhood_id, as_of_date, age_band, category_term_id, program_count, seat_count,
                                                      free_seat_count, youth_population, seats_per_1000, median_cost_cents,
                                                      transit_reachable_seat_count, reachable_per_1000, computed_at)
                 select {tenantId}, r.hood, {today}, r.band, r.category, r.programs, r.seats, r.free, r.population, r.per1000, r.median,
                        r.reachable, r.reachable_per1000, {computed}
                   from unnest({hood}::uuid[], {band}::text[], {category}::uuid[], {count}::int[], {seats}::int[], {free}::int[],
                               {population}::int[], {per1000}::numeric[], {median}::int[], {reachable}::int[], {reachablePer1000}::numeric[])
                        as r(hood, band, category, programs, seats, free, population, per1000, median, reachable, reachable_per1000)
                 """, ct).ConfigureAwait(false);

            // The desert score (D143), from what was just worked out and the surveys' barriers.
            List<BarrierRate> barriers = await db.Database.SqlQuery<BarrierRate>(
                    $"""
                     select r.neighbourhood_id as "NeighbourhoodId", count(*)::int as "Responses",
                            count(*) filter (where exists (select 1 from landscape.reported_barrier b where b.response_id = r.id))::int as "WithBarrier"
                       from landscape.survey_response r
                      where r.submitted_at is not null and r.neighbourhood_id is not null
                        and r.submitted_at >= {computed.AddYears(-BarrierYears)}
                      group by r.neighbourhood_id
                     """)
                .ToListAsync(ct).ConfigureAwait(false);
            IReadOnlyList<DesertScore> deserts = DesertMath.Scores(rows, barriers, await SurveyThresholdAsync(ct).ConfigureAwait(false));
            await db.Database.ExecuteSqlAsync($"delete from landscape.opportunity_desert where as_of_date = {today}", ct).ConfigureAwait(false);
            Guid[] desertHood = [.. deserts.Select(d => d.NeighbourhoodId)];
            string[] desertBand = [.. deserts.Select(d => d.AgeBand)];
            decimal[] score = [.. deserts.Select(d => d.Score)];
            int[] rank = [.. deserts.Select(d => d.Rank)];
            string[] drivers = [.. deserts.Select(d => JsonSerializer.Serialize(d.Breakdown, Json))];
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into landscape.opportunity_desert (tenant_id, neighbourhood_id, as_of_date, age_band, score, rank_in_tenant, drivers)
                 select {tenantId}, d.hood, {today}, d.band, d.score, d.rank, d.drivers::jsonb
                   from unnest({desertHood}::uuid[], {desertBand}::text[], {score}::numeric[], {rank}::int[], {drivers}::text[])
                        as d(hood, band, score, rank, drivers)
                 """, ct).ConfigureAwait(false);
            return rows.Count;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The county's survey threshold (<c>analytics.min_cell</c>), 10 unless set, never under 5.</summary>
    private async Task<int> SurveyThresholdAsync(CancellationToken ct)
    {
        Guid id = tenant.TenantId.Value;
        List<short> found = await db.Database.SqlQuery<short>($"select analytics.min_cell({id}, 'survey') as \"Value\"").ToListAsync(ct).ConfigureAwait(false);
        return found.Count == 0 ? 10 : Math.Max((int)found[0], 5);
    }

    /// <summary>
    /// The desert scores for <paramref name="ageBand"/> as last worked out, most of a desert first,
    /// each with its drivers; and the neighbourhoods with no score, having no population figure.
    /// </summary>
    public async Task<Result<DesertView>> DesertsAsync(string? ageBand, string locale, CancellationToken cancellationToken = default)
    {
        string band = ageBand is { Length: > 0 } ? ageBand : SupplyAgeBands.SchoolAge;
        if (!SupplyAgeBands.All.Contains(band, StringComparer.Ordinal))
        {
            return Result<DesertView>.Failure(Error.Validation("supply.age_band", "Choose 5 to 17, 5 to 9, 10 to 14 or 15 to 17."));
        }

        IReadOnlyList<NeighbourhoodEntry> hoods = await geography.GetNeighbourhoodListAsync(locale, cancellationToken).ConfigureAwait(false);
        Dictionary<Guid, string> names = hoods.ToDictionary(h => h.Id, h => h.Name);
        (DateOnly? asOf, List<StoredDesert> stored, List<Guid> measured) = await db.InTransactionAsync(async ct =>
        {
            List<DateOnly> latest = await db.Database.SqlQuery<DateOnly>(
                    $"select as_of_date as \"Value\" from landscape.supply_metric order by as_of_date desc limit 1")
                .ToListAsync(ct).ConfigureAwait(false);
            if (latest.Count == 0)
            {
                return ((DateOnly?)null, new List<StoredDesert>(), new List<Guid>());
            }

            DateOnly day = latest[0];
            List<StoredDesert> found = await db.Database.SqlQuery<StoredDesert>(
                    $"""
                     select neighbourhood_id as "NeighbourhoodId", score as "Score", rank_in_tenant as "Rank", drivers::text as "Drivers"
                       from landscape.opportunity_desert
                      where as_of_date = {day} and age_band = {band}
                      order by rank_in_tenant, neighbourhood_id
                     """)
                .ToListAsync(ct).ConfigureAwait(false);
            List<Guid> all = await db.Database.SqlQuery<Guid>(
                    $"select neighbourhood_id as \"Value\" from landscape.supply_metric where as_of_date = {day} and age_band = {band} and category_term_id is null")
                .ToListAsync(ct).ConfigureAwait(false);
            return ((DateOnly?)day, found, all);
        }, cancellationToken).ConfigureAwait(false);

        List<DesertRow> rows = [.. stored.Where(s => names.ContainsKey(s.NeighbourhoodId))
            .Select(s => new DesertRow(s.NeighbourhoodId, names[s.NeighbourhoodId], s.Score, s.Rank ?? 0,
                JsonSerializer.Deserialize<DesertBreakdown>(s.Drivers, Json) ?? new DesertBreakdown([], [])))];
        HashSet<Guid> scored = [.. stored.Select(s => s.NeighbourhoodId)];
        List<string> unscored = [.. measured.Where(h => !scored.Contains(h) && names.ContainsKey(h)).Select(h => names[h]).Order(StringComparer.CurrentCulture)];
        return Result<DesertView>.Success(new DesertView(asOf, band, rows, unscored, DesertDrivers.Weights));
    }

    /// <summary>Replaces the neighbourhoods' afternoon travel times with these.</summary>
    private async Task SaveTravelAsync(Guid tenantId, IReadOnlyList<TravelTime> travel, DateTimeOffset computed, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync(
            $"delete from landscape.travel_time where origin_kind = 'neighbourhood' and departure_band = {TravelTimes.Band}", ct).ConfigureAwait(false);
        Guid[] origin = [.. travel.Select(t => t.OriginId)];
        Guid[] site = [.. travel.Select(t => t.SiteId)];
        string[] mode = [.. travel.Select(t => t.Mode)];
        short[] minutes = [.. travel.Select(t => (short)t.Minutes)];
        short?[] transfers = [.. travel.Select(t => t.Transfers is { } n ? (short?)n : null)];
        await db.Database.ExecuteSqlAsync(
            $"""
             insert into landscape.travel_time (tenant_id, origin_kind, origin_id, site_id, mode, minutes, transfers, departure_band, computed_at)
             select {tenantId}, 'neighbourhood', t.origin, t.site, t.mode, t.minutes, t.transfers, {TravelTimes.Band}, {computed}
               from unnest({origin}::uuid[], {site}::uuid[], {mode}::text[], {minutes}::smallint[], {transfers}::smallint[])
                    as t(origin, site, mode, minutes, transfers)
             """, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Supply against need for <paramref name="ageBand"/> and <paramref name="category"/> (null for
    /// all) as last worked out, the neighbourhoods with fewest seats per 1,000 first and those with no
    /// population figure last.
    /// </summary>
    public async Task<Result<SupplyView>> SupplyAsync(string? ageBand, Guid? category, string locale, CancellationToken cancellationToken = default)
    {
        string band = ageBand is { Length: > 0 } ? ageBand : SupplyAgeBands.SchoolAge;
        if (!SupplyAgeBands.All.Contains(band, StringComparer.Ordinal))
        {
            return Result<SupplyView>.Failure(Error.Validation("supply.age_band", "Choose 5 to 17, 5 to 9, 10 to 14 or 15 to 17."));
        }

        IReadOnlyList<NeighbourhoodEntry> hoods = await geography.GetNeighbourhoodListAsync(locale, cancellationToken).ConfigureAwait(false);
        Dictionary<Guid, string> names = hoods.ToDictionary(h => h.Id, h => h.Name);
        (DateOnly? asOf, DateTimeOffset? computedAt, List<SupplyMetric> metrics, List<Guid> categoryIds, List<CensusFigure> figures) =
            await db.InTransactionAsync(async ct =>
            {
                List<DateOnly> latest = await db.Database.SqlQuery<DateOnly>(
                        $"select as_of_date as \"Value\" from landscape.supply_metric order by as_of_date desc limit 1")
                    .ToListAsync(ct).ConfigureAwait(false);
                if (latest.Count == 0)
                {
                    return ((DateOnly?)null, (DateTimeOffset?)null, new List<SupplyMetric>(), new List<Guid>(), new List<CensusFigure>());
                }

                DateOnly day = latest[0];
                List<SupplyMetric> rows = await db.Database.SqlQuery<SupplyMetric>(
                        $"""
                         select neighbourhood_id as "NeighbourhoodId", age_band as "AgeBand", category_term_id as "CategoryId",
                                program_count as "Programs", seat_count as "Seats", free_seat_count as "FreeSeats",
                                youth_population as "Population", seats_per_1000 as "SeatsPer1000", median_cost_cents as "MedianCostCents",
                                transit_reachable_seat_count as "ReachableSeats", reachable_per_1000 as "ReachablePer1000"
                           from landscape.supply_metric
                          where as_of_date = {day} and age_band = {band}
                            and category_term_id is not distinct from {category}::uuid
                         """)
                    .ToListAsync(ct).ConfigureAwait(false);
                List<Guid> categories = await db.Database.SqlQuery<Guid>(
                        $"select distinct category_term_id as \"Value\" from landscape.supply_metric where as_of_date = {day} and category_term_id is not null")
                    .ToListAsync(ct).ConfigureAwait(false);
                List<DateTimeOffset> at = await db.Database.SqlQuery<DateTimeOffset>(
                        $"select computed_at as \"Value\" from landscape.supply_metric where as_of_date = {day} order by computed_at desc limit 1")
                    .ToListAsync(ct).ConfigureAwait(false);
                return ((DateOnly?)day, (DateTimeOffset?)at.FirstOrDefault(), rows, categories, await FiguresAsync(ct).ConfigureAwait(false));
            }, cancellationToken).ConfigureAwait(false);

        Dictionary<Guid, CensusFigure> census = figures.Where(f => f.AgeBand == band).ToDictionary(f => f.NeighbourhoodId);
        List<SupplyRow> table = [.. metrics.Where(m => names.ContainsKey(m.NeighbourhoodId))
            .Select(m =>
            {
                CensusFigure? f = census.GetValueOrDefault(m.NeighbourhoodId);
                return new SupplyRow(m.NeighbourhoodId, names[m.NeighbourhoodId], m.Population, f?.MarginOfError, f?.Vintage,
                    m.Programs, m.Seats, m.FreeSeats, m.SeatsPer1000, m.MedianCostCents, m.ReachableSeats, m.ReachablePer1000);
            })
            .OrderBy(r => r.SeatsPer1000 is null).ThenBy(r => r.SeatsPer1000).ThenBy(r => r.Name, StringComparer.CurrentCulture)];

        IReadOnlyList<TermSummary> terms = categoryIds.Count == 0 ? [] : await taxonomy.GetTermsAsync(categoryIds, locale, cancellationToken).ConfigureAwait(false);
        List<SupplyCategory> categoryList = [.. terms.Select(t => new SupplyCategory(t.Id, t.Name ?? t.Code)).OrderBy(c => c.Name, StringComparer.CurrentCulture)];

        int seats = table.Sum(r => r.Seats);
        int? people = table.Count > 0 && table.All(r => r.Population is not null) ? table.Sum(r => r.Population!.Value) : null;
        SupplyTotals totals = new(people, seats, table.Sum(r => r.FreeSeats), SupplyMath.Per1000(seats, people));
        return Result<SupplyView>.Success(new SupplyView(asOf, computedAt, band, category, table, categoryList, totals, WindowDays));
    }
}

/// <summary>The arithmetic of supply against need (D141), apart from the database so it can be checked on its own.</summary>
public static class SupplyMath
{
    /// <summary>Whether a program for these ages counts in a band: any overlap, and no bound means none.</summary>
    public static bool Overlaps(int? ageMin, int? ageMax, string band)
    {
        (int low, int high) = SupplyAgeBands.Ages(band);
        return (ageMin ?? int.MinValue) <= high && (ageMax ?? int.MaxValue) >= low;
    }

    /// <summary>Seats per 1,000 young people, to two places; none without a population.</summary>
    public static decimal? Per1000(int seats, int? population) =>
        population is > 0 ? Math.Round(seats * 1000m / population.Value, 2, MidpointRounding.AwayFromZero) : null;

    /// <summary>The middle value, the mean of the middle two when there's an even number; none of nothing.</summary>
    public static int? Median(IEnumerable<int> values)
    {
        List<int> sorted = [.. values.Order()];
        if (sorted.Count == 0)
        {
            return null;
        }

        int middle = sorted.Count / 2;
        return sorted.Count % 2 == 1
            ? sorted[middle]
            : (int)Math.Round((sorted[middle - 1] + (long)sorted[middle]) / 2m, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// A row for every neighbourhood and band, with all categories, and one for each category that has
    /// programs there, or reachable from there, in that band. <paramref name="programs"/> is one row
    /// per program and site; <paramref name="quickest"/> is the quickest minutes from a
    /// neighbourhood's centre to a site, and <paramref name="centres"/> the neighbourhoods that have
    /// one (D142): the others' reachable seats are unknown, not none.
    /// </summary>
    public static IReadOnlyList<SupplyMetric> Rows(
        IEnumerable<Guid> neighbourhoods, IReadOnlyList<SupplyProgram> programs, IReadOnlyList<CensusFigure> figures,
        IReadOnlyDictionary<(Guid Origin, Guid Site), int> quickest, IReadOnlySet<Guid> centres)
    {
        ArgumentNullException.ThrowIfNull(neighbourhoods);
        ArgumentNullException.ThrowIfNull(programs);
        ArgumentNullException.ThrowIfNull(figures);
        ArgumentNullException.ThrowIfNull(quickest);
        ArgumentNullException.ThrowIfNull(centres);
        Dictionary<(Guid, string), int> population = figures.ToDictionary(f => (f.NeighbourhoodId, f.AgeBand), f => f.Population);
        List<SupplyMetric> rows = [];
        foreach (Guid hood in neighbourhoods.Distinct())
        {
            bool hasCentre = centres.Contains(hood);
            foreach (string band in SupplyAgeBands.All)
            {
                List<SupplyProgram> forBand = [.. programs.Where(p => Overlaps(p.AgeMin, p.AgeMax, band))];
                List<SupplyProgram> here = [.. forBand.Where(p => p.NeighbourhoodId == hood)];
                List<SupplyProgram> reached = hasCentre
                    ? [.. forBand.Where(p => quickest.TryGetValue((hood, p.SiteId), out int m) && m <= Transit.TravelTimes.ReachMinutes)]
                    : [];
                int? people = population.TryGetValue((hood, band), out int n) ? n : null;
                rows.Add(Row(hood, band, null, here, hasCentre ? reached : null, people));
                foreach (Guid category in here.Concat(reached).Where(p => p.CategoryId is not null).Select(p => p.CategoryId!.Value).Distinct())
                {
                    rows.Add(Row(hood, band, category, [.. here.Where(p => p.CategoryId == category)],
                        hasCentre ? [.. reached.Where(p => p.CategoryId == category)] : null, people));
                }
            }
        }

        return rows;
    }

    private static SupplyMetric Row(Guid hood, string band, Guid? category, List<SupplyProgram> here, List<SupplyProgram>? reached, int? people)
    {
        int seats = Whole(here.Sum(p => p.Seats ?? 0m));
        int free = Whole(here.Where(p => p.IsFree).Sum(p => p.Seats ?? 0m));

        // Prices are a program's, not a site's: each program once.
        int? median = Median(here.GroupBy(p => p.ListingId).Select(g => g.First().LowestCostCents).OfType<int>());
        int? reachable = reached is null ? null : Whole(reached.Sum(p => p.Seats ?? 0m));
        return new SupplyMetric(hood, band, category, here.Select(p => p.ListingId).Distinct().Count(), seats, free, people, Per1000(seats, people), median,
            reachable, reachable is { } r ? Per1000(r, people) : null);
    }

    private static int Whole(decimal value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
}

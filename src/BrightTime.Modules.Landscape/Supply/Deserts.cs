using BrightTime.Modules.Landscape.Contracts;

namespace BrightTime.Modules.Landscape.Supply;

/// <summary>
/// One driver of a neighbourhood's score (D143): its value there and the county's median, how far
/// short it falls (0 to 1), its weight, and the points it adds to the score. A neighbourhood's
/// drivers' points add up to its score.
/// </summary>
public sealed record DesertDriver(string Key, decimal Value, decimal Median, decimal Shortfall, int Weight, decimal Points);

/// <summary>A driver left out of a neighbourhood's score, and why (<see cref="DesertReasons"/>).</summary>
public sealed record DesertLeftOut(string Key, string Reason);

/// <summary>What a score is made of: stored as <c>opportunity_desert.drivers</c>.</summary>
public sealed record DesertBreakdown(IReadOnlyList<DesertDriver> Drivers, IReadOnlyList<DesertLeftOut> LeftOut);

/// <summary>One neighbourhood's score for one age band: 0 is as well served as the county's middle neighbourhood on every count, 100 has nothing.</summary>
public sealed record DesertScore(Guid NeighbourhoodId, string AgeBand, decimal Score, int Rank, DesertBreakdown Breakdown);

/// <summary>A neighbourhood's survey responses in the last two years, and how many reported a barrier.</summary>
public sealed record BarrierRate(Guid NeighbourhoodId, int Responses, int WithBarrier);

/// <summary>The drivers of the desert score, and their published weights.</summary>
public static class DesertDrivers
{
    /// <summary>Seats per 1,000 young people in the neighbourhood.</summary>
    public const string Seats = "seats";

    /// <summary>Seats within 45 minutes on foot or by transit, per 1,000.</summary>
    public const string Reach = "reach";

    /// <summary>The share of the neighbourhood's seats that are free to attend.</summary>
    public const string Free = "free";

    /// <summary>Of 5 to 9, 10 to 14 and 15 to 17, the share with no seats (5 to 17 only).</summary>
    public const string AgeGaps = "age_gaps";

    /// <summary>The share of survey responses that reported a barrier.</summary>
    public const string Barriers = "barriers";

    /// <summary>Out of 100. A driver left out has its weight shared among the rest in proportion.</summary>
    public static readonly IReadOnlyDictionary<string, int> Weights = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [Seats] = 30,
        [Reach] = 30,
        [Free] = 20,
        [AgeGaps] = 10,
        [Barriers] = 10,
    };

    public static readonly string[] Order = [Seats, Reach, Free, AgeGaps, Barriers];
}

/// <summary>Why a driver was left out of a neighbourhood's score.</summary>
public static class DesertReasons
{
    /// <summary>The neighbourhood has no centre, so reach wasn't worked out.</summary>
    public const string NoCentre = "no_centre";

    /// <summary>Fewer survey responses than the county's threshold: the rate would say something about too few people.</summary>
    public const string TooFewResponses = "too_few_responses";

    /// <summary>Age gaps compare the three narrower bands, so only count for 5 to 17.</summary>
    public const string SchoolAgeOnly = "school_age_only";
}

/// <summary>
/// The opportunity desert score (D143, M7's acceptance test), from supply against need. Each
/// driver is the shortfall from the county's median neighbourhood: at or above the median is 0,
/// half of it 0.5, none 1 (for barriers, the share above the median of what's left above it).
/// Age gaps are a share already. The score is 100 times the weighted mean of the shortfalls,
/// so each driver's points are its weight, scaled to the drivers used, times its shortfall.
/// </summary>
/// <remarks>
/// A neighbourhood with no population figure for a band has no score for it: seats per 1,000
/// can't be said. Medians are over the neighbourhoods with a value for that driver.
/// </remarks>
public static class DesertMath
{
    public static IReadOnlyList<DesertScore> Scores(IReadOnlyList<SupplyMetric> rows, IReadOnlyList<BarrierRate> barriers, int threshold)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(barriers);
        List<SupplyMetric> all = [.. rows.Where(r => r.CategoryId is null)];
        Dictionary<(Guid, string), SupplyMetric> byHoodBand = all.ToDictionary(r => (r.NeighbourhoodId, r.AgeBand));
        Dictionary<Guid, decimal> barrierRate = barriers.Where(b => b.Responses >= threshold && b.Responses > 0)
            .ToDictionary(b => b.NeighbourhoodId, b => Math.Round((decimal)b.WithBarrier / b.Responses, 2, MidpointRounding.AwayFromZero));
        decimal? barrierMedian = Median(barrierRate.Values);

        List<DesertScore> scores = [];
        foreach (string band in SupplyAgeBands.All)
        {
            List<SupplyMetric> scored = [.. all.Where(r => r.AgeBand == band && r.SeatsPer1000 is not null)];
            decimal? seatsMedian = Median(scored.Select(r => r.SeatsPer1000!.Value));
            decimal? reachMedian = Median(scored.Where(r => r.ReachablePer1000 is not null).Select(r => r.ReachablePer1000!.Value));
            decimal? freeMedian = Median(scored.Select(FreeShare));

            List<(Guid Hood, decimal Score, DesertBreakdown Breakdown)> inBand = [];
            foreach (SupplyMetric r in scored)
            {
                List<(string Key, decimal Value, decimal Median, decimal Shortfall)> used = [];
                List<DesertLeftOut> leftOut = [];
                used.Add((DesertDrivers.Seats, r.SeatsPer1000!.Value, seatsMedian!.Value, Below(r.SeatsPer1000!.Value, seatsMedian.Value)));
                if (r.ReachablePer1000 is { } reach && reachMedian is { } rm)
                {
                    used.Add((DesertDrivers.Reach, reach, rm, Below(reach, rm)));
                }
                else
                {
                    leftOut.Add(new DesertLeftOut(DesertDrivers.Reach, DesertReasons.NoCentre));
                }

                decimal free = FreeShare(r);
                used.Add((DesertDrivers.Free, free, freeMedian!.Value, Below(free, freeMedian.Value)));
                if (band == SupplyAgeBands.SchoolAge)
                {
                    int gaps = SupplyAgeBands.Parts.Count(p => !byHoodBand.TryGetValue((r.NeighbourhoodId, p), out SupplyMetric? part) || part.Seats == 0);
                    decimal share = Math.Round((decimal)gaps / SupplyAgeBands.Parts.Length, 4);
                    used.Add((DesertDrivers.AgeGaps, gaps, 0, share));
                }
                else
                {
                    leftOut.Add(new DesertLeftOut(DesertDrivers.AgeGaps, DesertReasons.SchoolAgeOnly));
                }

                if (barrierRate.TryGetValue(r.NeighbourhoodId, out decimal rate) && barrierMedian is { } bm)
                {
                    used.Add((DesertDrivers.Barriers, rate, bm, Above(rate, bm)));
                }
                else
                {
                    leftOut.Add(new DesertLeftOut(DesertDrivers.Barriers, DesertReasons.TooFewResponses));
                }

                int total = used.Sum(u => DesertDrivers.Weights[u.Key]);
                List<DesertDriver> drivers = [.. used.Select(u =>
                {
                    int weight = DesertDrivers.Weights[u.Key];
                    return new DesertDriver(u.Key, u.Value, u.Median, Math.Round(u.Shortfall, 4), weight,
                        Math.Round(100m * weight * u.Shortfall / total, 3, MidpointRounding.AwayFromZero));
                })];

                // The score is the points added up, so the breakdown always explains it exactly.
                inBand.Add((r.NeighbourhoodId, Math.Min(100m, drivers.Sum(d => d.Points)), new DesertBreakdown(drivers, leftOut)));
            }

            // Rank 1 is the most of a desert; equal scores share a rank.
            List<(Guid Hood, decimal Score, DesertBreakdown Breakdown)> ordered = [.. inBand.OrderByDescending(b => b.Score)];
            for (int i = 0; i < ordered.Count; i++)
            {
                int rank = 1 + ordered.Count(o => o.Score > ordered[i].Score);
                scores.Add(new DesertScore(ordered[i].Hood, band, ordered[i].Score, rank, ordered[i].Breakdown));
            }
        }

        return scores;
    }

    /// <summary>How far short of the median, 0 to 1: none at or above it.</summary>
    public static decimal Below(decimal value, decimal median) =>
        median <= 0 || value >= median ? 0 : (median - value) / median;

    /// <summary>For a share where more is worse: how far above the median, out of what's left above it.</summary>
    public static decimal Above(decimal value, decimal median) =>
        median >= 1 || value <= median ? 0 : (value - median) / (1 - median);

    public static decimal? Median(IEnumerable<decimal> values)
    {
        List<decimal> sorted = [.. values.Order()];
        if (sorted.Count == 0)
        {
            return null;
        }

        int middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    /// <summary>The share of seats that are free, to two places; none when there are no seats.</summary>
    private static decimal FreeShare(SupplyMetric r) =>
        r.Seats == 0 ? 0 : Math.Round((decimal)r.FreeSeats / r.Seats, 2, MidpointRounding.AwayFromZero);
}

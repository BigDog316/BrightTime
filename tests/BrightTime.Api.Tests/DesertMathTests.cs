using BrightTime.Modules.Landscape.Supply;

namespace BrightTime.Api.Tests;

/// <summary>
/// The desert score's arithmetic (D143), with no database: three neighbourhoods worked by hand.
/// Each driver is the shortfall from the county's median; a driver that can't be measured (no
/// centre, too few survey responses, age gaps outside 5 to 17) is left out and the others scaled to
/// 100; each driver's points add up to the score; ranks put the most of a desert first.
/// </summary>
public sealed class DesertMathTests
{
    private static readonly Guid H1 = Guid.NewGuid();
    private static readonly Guid H2 = Guid.NewGuid();
    private static readonly Guid H3 = Guid.NewGuid();

    private static SupplyMetric Row(Guid hood, string band, int seats, int free, decimal? per1000, decimal? reach) =>
        new(hood, band, null, seats > 0 ? 1 : 0, seats, free, per1000 is null ? null : 1000, per1000, null, null, reach);

    private static IReadOnlyList<DesertScore> Scores() => DesertMath.Scores(
        [
            // 5 to 17: seats per 1,000 20, 40 and 0 (median 20); reach 40 and 80 (median 60), the third with no centre;
            // free shares 0.5, 0.25 and 0 (median 0.25).
            Row(H1, "5_17", 10, 5, 20, 40), Row(H2, "5_17", 40, 10, 40, 80), Row(H3, "5_17", 0, 0, 0, null),
            // The narrower bands: the first has nothing for 5 to 9, the third nothing at all; only 5 to 9 has figures for two.
            Row(H1, "5_9", 0, 0, 0, 10), Row(H1, "10_14", 5, 2, null, null), Row(H1, "15_17", 5, 3, null, null),
            Row(H2, "5_9", 20, 10, 50, 50), Row(H2, "10_14", 10, 0, null, null), Row(H2, "15_17", 10, 0, null, null),
            Row(H3, "5_9", 0, 0, null, null), Row(H3, "10_14", 0, 0, null, null), Row(H3, "15_17", 0, 0, null, null),
            // A category row is never scored.
            new(H1, "5_17", Guid.NewGuid(), 1, 10, 5, 1000, 10, null, null, 10),
        ],
        [new BarrierRate(H1, 12, 6), new BarrierRate(H2, 12, 3), new BarrierRate(H3, 4, 4)],
        threshold: 10);

    [Fact]
    public void Each_driver_is_the_shortfall_from_the_median_and_its_points_make_the_score()
    {
        IReadOnlyList<DesertScore> scores = Scores();
        foreach (DesertScore s in scores)
        {
            s.Score.ShouldBe(s.Breakdown.Drivers.Sum(d => d.Points));
        }

        // The first: a third short on reach, one band of three with no seats, and barriers 0.5
        // against a median of 0.375 (0.2 of the way from it to all).
        DesertScore h1 = scores.Single(s => s.NeighbourhoodId == H1 && s.AgeBand == "5_17");
        h1.Breakdown.Drivers.Select(d => (d.Key, d.Value, d.Median, d.Shortfall, d.Weight, d.Points)).ShouldBe(
        [
            ("seats", 20m, 20m, 0m, 30, 0m),
            ("reach", 40m, 60m, 0.3333m, 30, 10m),
            ("free", 0.5m, 0.25m, 0m, 20, 0m),
            ("age_gaps", 1m, 0m, 0.3333m, 10, 3.333m),
            ("barriers", 0.5m, 0.375m, 0.2m, 10, 2m),
        ]);
        h1.Breakdown.LeftOut.ShouldBeEmpty();
        h1.Score.ShouldBe(15.333m);

        // The third: no seats at all. Reach (no centre) and barriers (4 responses) are left out,
        // so seats, free and age gaps share 100 as 50, 33.333 and 16.667.
        DesertScore h3 = scores.Single(s => s.NeighbourhoodId == H3 && s.AgeBand == "5_17");
        h3.Breakdown.Drivers.Select(d => (d.Key, d.Points)).ShouldBe([("seats", 50m), ("free", 33.333m), ("age_gaps", 16.667m)]);
        h3.Breakdown.LeftOut.ShouldBe([new DesertLeftOut("reach", "no_centre"), new DesertLeftOut("barriers", "too_few_responses")]);
        h3.Score.ShouldBe(100m);

        // The second is at or above the middle on everything.
        scores.Single(s => s.NeighbourhoodId == H2 && s.AgeBand == "5_17").Score.ShouldBe(0m);
        scores.Where(s => s.AgeBand == "5_17").OrderBy(s => s.Rank).Select(s => s.NeighbourhoodId).ShouldBe([H3, H1, H2]);
    }

    [Fact]
    public void A_narrow_band_leaves_age_gaps_out_and_neighbourhoods_without_figures_have_no_score()
    {
        IReadOnlyList<DesertScore> scores = Scores();
        DesertScore young = scores.Single(s => s.NeighbourhoodId == H1 && s.AgeBand == "5_9");
        young.Breakdown.LeftOut.ShouldBe([new DesertLeftOut("age_gaps", "school_age_only")]);
        young.Breakdown.Drivers.Sum(d => d.Weight).ShouldBe(90);
        young.Score.ShouldBe(young.Breakdown.Drivers.Sum(d => d.Points));
        young.Rank.ShouldBe(1);

        scores.Where(s => s.AgeBand == "10_14" || s.AgeBand == "15_17").ShouldBeEmpty();
        scores.ShouldNotContain(s => s.NeighbourhoodId == H3 && s.AgeBand == "5_9");
        scores.Count.ShouldBe(5);
    }

    [Fact]
    public void Shortfalls_and_medians()
    {
        DesertMath.Below(10, 20).ShouldBe(0.5m);
        DesertMath.Below(25, 20).ShouldBe(0m);
        DesertMath.Below(5, 0).ShouldBe(0m);
        DesertMath.Above(0.6m, 0.2m).ShouldBe(0.5m);
        DesertMath.Above(0.1m, 0.2m).ShouldBe(0m);
        DesertMath.Above(1m, 1m).ShouldBe(0m);
        DesertMath.Median([]).ShouldBeNull();
        DesertMath.Median([3m, 1m, 2m]).ShouldBe(2m);
        DesertMath.Median([1m, 2m]).ShouldBe(1.5m);
    }
}

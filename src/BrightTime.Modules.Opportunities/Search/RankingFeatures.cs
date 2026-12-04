using BrightTime.SharedKernel.Geo;
using BrightTime.SharedKernel.Text;

namespace BrightTime.Modules.Opportunities.Search;

/// <summary>
/// The complete set of inputs the finder's ranking may use. Nothing else.
/// </summary>
/// <remarks>
/// <para>
/// A closed list, on purpose. Each field is a text match, a distance from an
/// anchor the user chose, time until a start, declared interests, or popularity.
/// Race, ethnicity, income, disability, accommodation need, immigration status,
/// and school performance are not here, and must not be added. Accommodation is
/// a filter the user applies, never a reason to rank one listing above another.
/// A test enumerates this type's properties and fails if one of those names
/// appears.
/// </para>
/// </remarks>
public sealed record RankingFeatures(
    double TextRank,
    double? DistanceMetres,
    double? DaysUntilStart,
    int InterestOverlap,
    double Popularity);

/// <summary>The ranking function, and the explanation shown beside each result.</summary>
public static class RelevanceScorer
{
    // Mirrors the weights in db/queries/search-listings.sql. Changing one here
    // without the other makes the reference query and the application disagree.
    public const double TextWeight = 0.45;
    public const double DistanceWeight = 0.20;
    public const double StartSoonWeight = 0.15;
    public const double InterestWeight = 0.12;
    public const double PopularityWeight = 0.08;

    public const double DistanceScaleMetres = 4000.0;
    public const double StartSoonScaleDays = 30.0;
    public const double MissingDistanceScore = 0.5;
    public const double MissingStartScore = 0.3;

    public static double Score(RankingFeatures features)
    {
        ArgumentNullException.ThrowIfNull(features);

        double text = Math.Min(features.TextRank * 4.0, 1.0);

        double distance = features.DistanceMetres is { } metres
            ? Math.Exp(-metres / DistanceScaleMetres)
            : MissingDistanceScore;

        double startSoon = features.DaysUntilStart is { } days
            ? Math.Exp(-Math.Max(days, 0.0) / StartSoonScaleDays)
            : MissingStartScore;

        double interest = Math.Min(features.InterestOverlap / 3.0, 1.0);
        double popularity = Math.Min(features.Popularity / 100.0, 1.0);

        return Math.Round(
            TextWeight * Math.Max(text, 0.0)
            + DistanceWeight * distance
            + StartSoonWeight * startSoon
            + InterestWeight * interest
            + PopularityWeight * Math.Max(popularity, 0.0),
            6);
    }

    /// <summary>
    /// The factors that moved the score, for the result card, so a family can see why a listing
    /// was shown. Phrases, which the interface renders in the reader's language.
    /// </summary>
    /// <param name="features">What the score was made of.</param>
    /// <param name="unit">The tenant's unit, which a distance is given in (D185).</param>
    public static IReadOnlyList<Phrase> Explain(RankingFeatures features, DistanceUnit unit)
    {
        ArgumentNullException.ThrowIfNull(features);

        List<Phrase> reasons = [];

        if (features.TextRank > 0)
        {
            reasons.Add(Phrase.Of("finder.reason.matches_search"));
        }

        if (features.DistanceMetres is { } metres)
        {
            reasons.Add(DistanceReason(metres, unit));
        }

        if (features.DaysUntilStart is { } days)
        {
            reasons.Add(days < 1
                ? Phrase.Of("finder.reason.starts_today")
                : Phrase.Of("finder.reason.starts_in_days", ("days", (int)Math.Ceiling(days))));
        }

        if (features.InterestOverlap > 0)
        {
            reasons.Add(Phrase.Of("finder.reason.matches_interests", ("count", features.InterestOverlap)));
        }

        return reasons;
    }

    /// <summary>
    /// How far, in the tenant's unit (D185): metres under a kilometre, or feet under a tenth of a
    /// mile (to the nearest 10), then kilometres or miles to one decimal place.
    /// </summary>
    public static Phrase DistanceReason(double metres, DistanceUnit unit)
    {
        if (unit == DistanceUnit.Kilometres)
        {
            return metres < 1000
                ? Phrase.Of("finder.reason.metres_away", ("metres", (int)Math.Round(metres)))
                : Phrase.Of("finder.reason.km_away", ("km", Math.Round((decimal)metres / 1000m, 1)));
        }

        const double MetresPerFoot = 0.3048;
        return metres < 160.9344
            ? Phrase.Of("finder.reason.feet_away", ("feet", (int)Math.Round(metres / MetresPerFoot / 10, MidpointRounding.AwayFromZero) * 10))
            : Phrase.Of("finder.reason.miles_away", ("miles", unit.Amount(metres)));
    }
}

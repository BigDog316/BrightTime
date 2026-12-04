using System.Globalization;

namespace BrightTime.SharedKernel.Geo;

/// <summary>
/// How a county reads distances to families (D185): miles, as New York does, unless its tenant
/// file asks for kilometres. Only what's shown changes; every distance is kept and sent in metres.
/// </summary>
public enum DistanceUnit
{
    Miles,
    Kilometres,
}

public static class DistanceUnits
{
    public const string MilesCode = "mi";
    public const string KilometresCode = "km";

    private const decimal MetresPerMile = 1609.344m;

    private static readonly int[] KilometreRadii = [1_000, 2_000, 5_000, 10_000, 25_000];

    /// <summary>½, 1, 2, 5, 10 and 25 miles, in whole metres.</summary>
    private static readonly int[] MileRadii = [.. new[] { 0.5m, 1m, 2m, 5m, 10m, 25m }.Select(m => (int)Math.Round(m * MetresPerMile))];

    /// <summary>The unit's code in the database, the tenant file and the API: <c>mi</c> or <c>km</c>.</summary>
    public static string Code(this DistanceUnit unit) => unit == DistanceUnit.Kilometres ? KilometresCode : MilesCode;

    public static bool TryParse(string? code, out DistanceUnit unit)
    {
        switch (code?.Trim().ToUpperInvariant())
        {
            case "MI":
                unit = DistanceUnit.Miles;
                return true;
            case "KM":
                unit = DistanceUnit.Kilometres;
                return true;
            default:
                unit = DistanceUnit.Miles;
                return false;
        }
    }

    /// <summary>The radius choices a search offers in this unit, in metres, as <c>radiusM</c> takes them.</summary>
    public static IReadOnlyList<int> RadiusChoices(this DistanceUnit unit) => unit == DistanceUnit.Kilometres ? KilometreRadii : MileRadii;

    /// <summary>
    /// A distance in this unit, to one decimal place, with no ".0" on a whole number: 2 miles, not
    /// 2.0, and ½ mile as 0.5.
    /// </summary>
    public static decimal Amount(this DistanceUnit unit, double metres)
    {
        decimal value = Math.Round((decimal)metres / (unit == DistanceUnit.Kilometres ? 1000m : MetresPerMile), 1, MidpointRounding.AwayFromZero);
        return value == decimal.Truncate(value) ? decimal.Truncate(value) : value;
    }

    /// <summary>The amount as the invariant culture writes it, for a test or a log.</summary>
    public static string AmountText(this DistanceUnit unit, double metres) =>
        unit.Amount(metres).ToString(CultureInfo.InvariantCulture);
}

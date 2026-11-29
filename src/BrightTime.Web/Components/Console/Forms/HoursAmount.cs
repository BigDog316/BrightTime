using BrightTime.Localisation;

namespace BrightTime.Web.Components.Console.Forms;

/// <summary>Minutes as hours to two places, the way hours are shown everywhere (D133): "12.5 h".</summary>
public static class HoursAmount
{
    public static string Of(Text text, int minutes)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Format("hours.amount", ("hours", text.Number(Math.Round(minutes / 60m, 2))));
    }

    /// <summary>Minutes as an hours field's value, invariant: "1.5".</summary>
    public static string Field(int minutes) => (minutes / 60m).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>An hours field's value as minutes, or null when it isn't a number of hours.</summary>
    public static int? Parse(string? hours) =>
        decimal.TryParse(hours, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out decimal h) && h is > 0 and < 100
            ? (int)Math.Round(h * 60m)
            : null;
}

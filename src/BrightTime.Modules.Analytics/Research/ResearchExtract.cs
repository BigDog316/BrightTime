using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BrightTime.Modules.Analytics.Contracts;

namespace BrightTime.Modules.Analytics.Research;

/// <summary>
/// One young person's attendance at one program on one day, as the nightly facts hold it: their
/// county pseudonym, where and what, their age band then, and how often and long they were there.
/// </summary>
public sealed record ResearchSource(byte[] YouthKey, DateOnly Day, Guid ListingId, string? Area, string? Town, string? Category, string AgeBand, int Present, int Minutes);

/// <summary>One row of an extract: a pseudonym new to this export, the quasi-identifiers as generalised, and the measures.</summary>
public sealed record ResearchRow(string Person, string AgeBand, string Area, string Category, int DaysAttended, int Minutes, int Programs);

/// <summary>What generalising did: the level chosen (0 none to 4 most), the rows kept and dropped, and the smallest group kept.</summary>
public sealed record ResearchExtractResult(IReadOnlyList<ResearchRow> Rows, int Level, int Dropped, int People, int SmallestGroup);

/// <summary>
/// Builds a k-anonymous research extract (D146) from the pseudonymous facts. One row per young
/// person, area and category over the period: days there, minutes, programs. Age band, area and
/// category are the quasi-identifiers; they're generalised by levels until no more than
/// <see cref="MaxDroppedShare"/> of the rows sit in a group of fewer than k people, and the rows
/// still in such groups are dropped (and counted).
/// </summary>
/// <remarks>
/// <para>
/// The levels: 0 as recorded; 1 neighbourhood to town; 2 town to the county; 3 the school-age bands
/// to 5 to 17; 4 category to any. Groups are counted in people, not rows, so a young person with two
/// rows in one group counts once.
/// </para>
/// <para>
/// Pseudonyms are re-keyed for every export with a key made for it and thrown away (an HMAC of the
/// county pseudonym), so two exports can't be joined on them, and nobody, the platform included,
/// can turn one back. Rows go out ordered by pseudonym, so their order says nothing.
/// </para>
/// </remarks>
public static class ResearchExtract
{
    /// <summary>The most of the rows that may be dropped before generalising further.</summary>
    public const double MaxDroppedShare = 0.05;

    public const int Levels = 5;

    public const string County = "county";

    public const string AnyCategory = "any";

    public const string SchoolAge = "5_17";

    public static ResearchExtractResult Build(IReadOnlyList<ResearchSource> source, int k, byte[] exportKey)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(exportKey);
        ArgumentOutOfRangeException.ThrowIfLessThan(k, 1);

        // Each young person's age band is the one on their latest day there.
        Dictionary<string, string> bandOf = source
            .GroupBy(s => Convert.ToHexString(s.YouthKey))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Day).First().AgeBand, StringComparer.Ordinal);
        List<Base> rows = [.. source
            .GroupBy(s => (Key: Convert.ToHexString(s.YouthKey), s.Area, s.Town, s.Category))
            .Select(g => new Base(g.Key.Key, bandOf[g.Key.Key], g.Key.Area, g.Key.Town, g.Key.Category,
                g.Where(s => s.Present > 0).Select(s => s.Day).Distinct().Count(), g.Sum(s => s.Minutes), g.Select(s => s.ListingId).Distinct().Count()))];

        int level = Levels - 1;
        HashSet<int> small = [];
        for (int l = 0; l < Levels; l++)
        {
            small = SmallGroups(rows, l, k);
            if (rows.Count == 0 || small.Count <= MaxDroppedShare * rows.Count)
            {
                level = l;
                break;
            }
        }

        if (level == Levels - 1)
        {
            small = SmallGroups(rows, level, k);
        }

        using HMACSHA256 hmac = new(exportKey);
        List<ResearchRow> kept = [];
        for (int i = 0; i < rows.Count; i++)
        {
            if (small.Contains(i))
            {
                continue;
            }

            Base r = rows[i];
            (string band, string area, string category) = Generalise(r, level);
            string person = Convert.ToHexString(hmac.ComputeHash(Encoding.ASCII.GetBytes(r.Key)))[..16].ToLowerInvariant();
            kept.Add(new ResearchRow(person, band, area, category, r.Days, r.Minutes, r.Programs));
        }

        List<ResearchRow> ordered = [.. kept.OrderBy(r => r.Person, StringComparer.Ordinal).ThenBy(r => r.Area, StringComparer.Ordinal).ThenBy(r => r.Category, StringComparer.Ordinal)];
        int smallest = ordered.Count == 0 ? 0 : ordered.GroupBy(r => (r.AgeBand, r.Area, r.Category)).Min(g => g.Select(r => r.Person).Distinct().Count());
        return new ResearchExtractResult(ordered, level, small.Count, ordered.Select(r => r.Person).Distinct().Count(), smallest);
    }

    /// <summary>The CSV: a header, then one line per row; nothing in it needs quoting but is quoted where it might.</summary>
    public static string Csv(IReadOnlyList<ResearchRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        StringBuilder csv = new("person,age_band,area,category,days_attended,minutes,programs\n");
        foreach (ResearchRow r in rows)
        {
            csv.Append(r.Person).Append(',').Append(Cell(r.AgeBand)).Append(',').Append(Cell(r.Area)).Append(',').Append(Cell(r.Category)).Append(',')
                .Append(r.DaysAttended.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(r.Minutes.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(r.Programs.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return csv.ToString();
    }

    /// <summary>The indices of the rows in groups of fewer than <paramref name="k"/> people at <paramref name="level"/>.</summary>
    private static HashSet<int> SmallGroups(List<Base> rows, int level, int k)
    {
        Dictionary<(string, string, string), HashSet<string>> people = [];
        for (int i = 0; i < rows.Count; i++)
        {
            (string, string, string) group = Generalise(rows[i], level);
            if (!people.TryGetValue(group, out HashSet<string>? set))
            {
                people[group] = set = new HashSet<string>(StringComparer.Ordinal);
            }

            set.Add(rows[i].Key);
        }

        HashSet<int> small = [];
        for (int i = 0; i < rows.Count; i++)
        {
            if (people[Generalise(rows[i], level)].Count < k)
            {
                small.Add(i);
            }
        }

        return small;
    }

    private static (string Band, string Area, string Category) Generalise(Base r, int level)
    {
        string area = level switch
        {
            0 => r.Area ?? r.Town ?? County,
            1 => r.Town ?? County,
            _ => County,
        };
        string band = level >= 3 && r.Band is AnalyticsAgeBands.FiveToNine or AnalyticsAgeBands.TenToFourteen or AnalyticsAgeBands.FifteenToSeventeen
            ? SchoolAge
            : r.Band;
        string category = level >= 4 ? AnyCategory : r.Category ?? AnyCategory;
        return (band, area, category);
    }

    private static string Cell(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;

    private sealed record Base(string Key, string Band, string? Area, string? Town, string? Category, int Days, int Minutes, int Programs);
}

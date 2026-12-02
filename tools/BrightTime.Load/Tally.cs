using System.Globalization;
using System.Text;

namespace BrightTime.Load;

/// <summary>One worker's answers by kind: each request's status and milliseconds.</summary>
internal sealed class Tally
{
    private readonly Dictionary<string, List<(int Status, double Milliseconds)>> _byKind = new(StringComparer.Ordinal);

    public void Add(string kind, int status, double milliseconds)
    {
        if (!_byKind.TryGetValue(kind, out List<(int, double)>? answers))
        {
            _byKind[kind] = answers = [];
        }

        answers.Add((status, milliseconds));
    }

    public static Tally Merge(IEnumerable<Tally> tallies)
    {
        Tally all = new();
        foreach (Tally tally in tallies)
        {
            foreach ((string kind, List<(int, double)> answers) in tally._byKind)
            {
                if (!all._byKind.TryGetValue(kind, out List<(int, double)>? into))
                {
                    all._byKind[kind] = into = [];
                }

                into.AddRange(answers);
            }
        }

        return all;
    }

    public IReadOnlyList<Line> Lines(TimeSpan measured)
    {
        List<Line> lines = [.. _byKind.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => Line.Of(k.Key, k.Value, measured))];
        if (lines.Count > 1)
        {
            lines.Add(Line.Of("all", [.. _byKind.Values.SelectMany(a => a)], measured));
        }

        return lines;
    }

    /// <summary>Statuses and how many of each, all kinds together: 0 is no answer, -1 a timeout.</summary>
    public string Statuses() =>
        string.Join(", ", _byKind.Values.SelectMany(a => a).GroupBy(a => a.Status).OrderBy(g => g.Key)
            .Select(g => string.Create(CultureInfo.InvariantCulture, $"{Status(g.Key)} x {g.Count()}")));

    private static string Status(int status) => status switch
    {
        0 => "no answer",
        -1 => "timed out",
        _ => status.ToString(CultureInfo.InvariantCulture),
    };
}

/// <summary>A kind's numbers: failures are 5xx or no answer; limited is 429.</summary>
internal sealed record Line(string Kind, int Requests, double PerSecond, double P50, double P95, double P99, double Max, int Failed, int Limited)
{
    public static Line Of(string kind, List<(int Status, double Milliseconds)> answers, TimeSpan measured)
    {
        double[] times = [.. answers.Select(a => a.Milliseconds).Order()];
        return new Line(
            kind,
            answers.Count,
            answers.Count / Math.Max(measured.TotalSeconds, 0.001),
            Percentile(times, 0.50),
            Percentile(times, 0.95),
            Percentile(times, 0.99),
            times.Length == 0 ? 0 : times[^1],
            answers.Count(a => a.Status is <= 0 or >= 500),
            answers.Count(a => a.Status == 429));
    }

    /// <summary>Nearest rank, on times already in order.</summary>
    public static double Percentile(double[] ordered, double p) =>
        ordered.Length == 0 ? 0 : ordered[Math.Clamp((int)Math.Ceiling(p * ordered.Length) - 1, 0, ordered.Length - 1)];

    public static string Table(IReadOnlyList<Line> lines)
    {
        StringBuilder table = new();
        table.AppendLine(CultureInfo.InvariantCulture, $"{"kind",-14}{"requests",10}{"per sec",10}{"p50 ms",9}{"p95 ms",9}{"p99 ms",9}{"max ms",9}{"failed",8}{"429",7}");
        foreach (Line l in lines)
        {
            table.AppendLine(CultureInfo.InvariantCulture, $"{l.Kind,-14}{l.Requests,10}{l.PerSecond,10:0.0}{l.P50,9:0}{l.P95,9:0}{l.P99,9:0}{l.Max,9:0}{l.Failed,8}{l.Limited,7}");
        }

        return table.ToString();
    }
}

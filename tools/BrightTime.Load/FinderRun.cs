using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrightTime.Load;

/// <summary>
/// N people searching at once (D155): each worker sends a request, waits for all of it, and sends
/// the next, so <c>--users</c> requests are always in flight. Filters are drawn at random so the
/// database's caches see what a real evening's searches look like, not one query repeated.
/// </summary>
internal static partial class FinderRun
{
    private static readonly string[] Words =
    [
        "robotics", "art", "soccer", "coding", "music", "swim", "dance", "science", "tutoring", "chess",
        "theater", "basketball", "reading", "camp", "garden", "robtics", "after school", "homework help",
    ];

    private static readonly string[] Kinds = ["program", "event", "job", "resource"];

    private static readonly string[] Sorts = ["relevance", "soonest", "newest"];

    public static async Task<int> RunAsync(Options options, CancellationToken ct)
    {
        Uri? web = options.Url("web");
        Uri? api = options.Url("api");
        if (web is null && api is null)
        {
            throw new UsageException("finder needs --web, --api, or both.");
        }

        int users = options.Whole("users", 200);
        TimeSpan duration = TimeSpan.FromSeconds(options.Whole("duration", 60));
        TimeSpan warmup = TimeSpan.FromSeconds(options.Whole("warmup", 10, min: 0));
        double p95Limit = options.Number("p95-ms", 1000);
        double p99Limit = options.Number("p99-ms", 3000);
        double maxErrors = options.Number("max-errors", 0.001);

        using HttpClient http = Http.Client(users, options.Text("api-key"), options.Address("connect"));
        string[] slugs = await SlugsAsync(http, web, api, ct);
        if (slugs.Length == 0)
        {
            await Console.Error.WriteLineAsync("Found no published listings to open: is the site seeded?");
            return 1;
        }

        (string Kind, int Weight)[] mix =
        [
            .. web is null ? [] : new[] { ("search", 45), ("listing", 25) },
            .. api is null ? [] : new[] { ("api-search", 20), ("api-listing", 10) },
        ];
        int total = mix.Sum(m => m.Weight);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"finder: {users} in flight, {warmup.TotalSeconds:0} s warm-up then {duration.TotalSeconds:0} s measured, {slugs.Length} listings, {string.Join(", ", mix.Select(m => m.Kind))}"));

        long started = Stopwatch.GetTimestamp();
        TimeSpan end = warmup + duration;
        Tally[] tallies = [.. Enumerable.Range(0, users).Select(_ => new Tally())];
        await Task.WhenAll(Enumerable.Range(0, users).Select(i => WorkAsync(i, tallies[i])));

        Tally all = Tally.Merge(tallies);
        IReadOnlyList<Line> lines = all.Lines(duration);
        Console.WriteLine();
        Console.Write(Line.Table(lines));
        Console.WriteLine("statuses: " + all.Statuses());

        List<string> failures = [];
        foreach (Line line in lines.Where(l => l.Kind != "all"))
        {
            if (line.P95 > p95Limit)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{line.Kind} p95 {line.P95:0} ms is over {p95Limit:0} ms"));
            }

            if (line.P99 > p99Limit)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{line.Kind} p99 {line.P99:0} ms is over {p99Limit:0} ms"));
            }
        }

        if (lines.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("FAILED: no request finished while measuring");
            return 1;
        }

        Line overall = lines[^1];
        if (overall.Failed > overall.Requests * maxErrors)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{overall.Failed} of {overall.Requests} requests failed, more than {maxErrors:P2}"));
        }

        if (overall.Limited > 0)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture,
                $"{overall.Limited} requests were rate limited (429), so this measured the limiter: raise the limits for the run, or send --api-key"));
        }

        Console.WriteLine();
        Console.WriteLine(failures.Count == 0 ? "PASSED" : "FAILED: " + string.Join("; ", failures));
        return failures.Count == 0 ? 0 : 1;

        async Task WorkAsync(int worker, Tally tally)
        {
            // Ramp up over the warm-up, not all at once.
            if (warmup > TimeSpan.Zero)
            {
                await Task.Delay(warmup * worker / users / 2, ct);
            }

            while (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(started) < end)
            {
                string kind = Pick(mix, total);
                Uri uri = kind switch
                {
                    "search" => new Uri(web!, "search" + WebQuery()),
                    "listing" => new Uri(web!, "listings/" + Uri.EscapeDataString(Any(slugs))),
                    "api-search" => new Uri(api!, "api/v1/public/listings" + ApiQuery()),
                    _ => new Uri(api!, "api/v1/public/listings/" + Uri.EscapeDataString(Any(slugs))),
                };

                long sent = Stopwatch.GetTimestamp();
                int status = await Http.GetAsync(http, uri, ct);
                double milliseconds = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                TimeSpan at = Stopwatch.GetElapsedTime(started);
                if (at >= warmup && at < end && !ct.IsCancellationRequested)
                {
                    tally.Add(kind, status, milliseconds);
                }
            }
        }
    }

    /// <summary>What the website's search form sends: a few of its filters, each one sometimes.</summary>
    private static string WebQuery()
    {
        List<string> parts = [];
        if (Chance(70))
        {
            parts.Add("q=" + Uri.EscapeDataString(Any(Words)));
        }

        if (Chance(30))
        {
            parts.Add("kind=" + Any(Kinds));
        }

        if (Chance(30))
        {
            parts.Add("age=" + RandomNumberGenerator.GetInt32(5, 18).ToString(CultureInfo.InvariantCulture));
        }

        if (Chance(15))
        {
            parts.Add("free=1");
        }

        if (Chance(30))
        {
            parts.Add("sort=" + Any(Sorts));
        }

        return parts.Count == 0 ? string.Empty : "?" + string.Join('&', parts);
    }

    /// <summary>What a partner's app asks the API: the same filters, under the API's names.</summary>
    private static string ApiQuery()
    {
        List<string> parts = ["limit=20"];
        if (Chance(70))
        {
            parts.Add("q=" + Uri.EscapeDataString(Any(Words)));
        }

        if (Chance(30))
        {
            parts.Add("kind=" + Any(Kinds));
        }

        if (Chance(30))
        {
            parts.Add("age=" + RandomNumberGenerator.GetInt32(5, 18).ToString(CultureInfo.InvariantCulture));
        }

        if (Chance(15))
        {
            parts.Add("free=true");
        }

        if (Chance(30))
        {
            parts.Add("sort=" + Any(Sorts));
        }

        return "?" + string.Join('&', parts);
    }

    /// <summary>Published listings' slugs: from the API's pages when there is one, else the website's search page.</summary>
    private static async Task<string[]> SlugsAsync(HttpClient http, Uri? web, Uri? api, CancellationToken ct)
    {
        HashSet<string> slugs = new(StringComparer.Ordinal);
        if (api is not null)
        {
            string? cursor = null;
            for (int page = 0; page < 10; page++)
            {
                Uri uri = new(api, "api/v1/public/listings?limit=100" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor)));
                using HttpResponseMessage response = await http.GetAsync(uri, ct);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"{uri} answered {(int)response.StatusCode}."));
                }

                using JsonDocument json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                foreach (JsonElement item in json.RootElement.GetProperty("items").EnumerateArray())
                {
                    slugs.Add(item.GetProperty("slug").GetString()!);
                }

                cursor = json.RootElement.TryGetProperty("nextCursor", out JsonElement next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
                if (cursor is null)
                {
                    break;
                }
            }
        }
        else if (web is not null)
        {
            string page = await http.GetStringAsync(new Uri(web, "search"), ct);
            foreach (Match m in ListingLink().Matches(page))
            {
                slugs.Add(m.Groups[1].Value);
            }
        }

        return [.. slugs];
    }

    [GeneratedRegex("href=\"/listings/([a-z0-9-]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex ListingLink();

    private static string Pick((string Kind, int Weight)[] mix, int total)
    {
        int roll = RandomNumberGenerator.GetInt32(total);
        foreach ((string kind, int weight) in mix)
        {
            if ((roll -= weight) < 0)
            {
                return kind;
            }
        }

        return mix[^1].Kind;
    }

    private static bool Chance(int percent) => RandomNumberGenerator.GetInt32(100) < percent;

    private static string Any(string[] from) => from[RandomNumberGenerator.GetInt32(from.Length)];
}

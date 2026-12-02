using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace BrightTime.Load;

/// <summary>
/// The August opening (D155): every family applies at once, keeps its Idempotency-Key, and when
/// the county says it's busy waits what <c>Retry-After</c> says (give or take half, so the
/// retries don't arrive together) and tries again. The run passes when every family got through
/// with one application and none got any other error.
/// </summary>
internal static class OpeningRun
{
    private const string Busy = "urn:brighttime:problem:registration.busy";

    public static async Task<int> RunAsync(Options options, CancellationToken ct)
    {
        Uri api = options.Url("api") ?? throw new UsageException("opening needs --api.");
        string file = options.Text("tokens") ?? throw new UsageException("opening needs --tokens.");
        string? listing = options.Text("listing");
        TimeSpan spread = TimeSpan.FromSeconds(options.Whole("spread", 0, min: 0));
        TimeSpan giveUp = TimeSpan.FromSeconds(options.Whole("give-up", 600));

        List<Family> families = [];
        foreach (string raw in await File.ReadAllLinesAsync(file, ct))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            string[] parts = line.Split(',', StringSplitOptions.TrimEntries);
            Guid member = parts.Length >= 2 && Guid.TryParse(parts[1], out Guid m) ? m : throw new UsageException($"Not \"token,member[,listing]\": {Shorten(line)}");
            Guid forListing = parts.Length >= 3 && Guid.TryParse(parts[2], out Guid l) ? l
                : Guid.TryParse(listing, out Guid shared) ? shared
                : throw new UsageException("Give --listing, or a listing id on every line.");
            families.Add(new Family(parts[0], member, forListing));
        }

        if (families.Count == 0)
        {
            throw new UsageException($"{file} has no families.");
        }

        using HttpClient http = Http.Client(families.Count, apiKey: null, options.Address("connect"));
        http.BaseAddress = api;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"opening: {families.Count} families applying {(spread == TimeSpan.Zero ? "at once" : $"over {spread.TotalSeconds:0} s")}"));

        long started = Stopwatch.GetTimestamp();
        Outcome[] outcomes = await Task.WhenAll(families.Select((f, i) => ApplyAsync(f, i)));
        TimeSpan took = Stopwatch.GetElapsedTime(started);

        Outcome[] through = [.. outcomes.Where(o => o.Through)];
        double[] times = [.. through.Select(o => o.Seconds).Order()];
        Console.WriteLine();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"families:            {families.Count}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"got through:         {through.Length}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"told busy (503):     {outcomes.Sum(o => o.Busy)} times, {outcomes.Count(o => o.Busy > 0)} families"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rate limited (429):  {outcomes.Sum(o => o.Limited)} times"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"time to get through: p50 {Line.Percentile(times, 0.5):0.0} s, p95 {Line.Percentile(times, 0.95):0.0} s, max {(times.Length == 0 ? 0 : times[^1]):0.0} s"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"tries:               max {outcomes.Max(o => o.Tries)}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"whole run:           {took.TotalSeconds:0.0} s"));

        Outcome[] lost = [.. outcomes.Where(o => !o.Through)];
        foreach (IGrouping<string, Outcome> why in lost.GroupBy(o => o.Why ?? "?", StringComparer.Ordinal))
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  not through, {why.Count()}: {why.Key}"));
        }

        Console.WriteLine();
        Console.WriteLine(lost.Length == 0 ? "PASSED" : string.Create(CultureInfo.InvariantCulture, $"FAILED: {lost.Length} families didn't get through"));
        return lost.Length == 0 ? 0 : 1;

        async Task<Outcome> ApplyAsync(Family family, int index)
        {
            if (spread > TimeSpan.Zero)
            {
                await Task.Delay(spread * index / families.Count, ct);
            }

            string key = "load-" + Guid.NewGuid().ToString("N");
            long began = Stopwatch.GetTimestamp();
            int tries = 0, busy = 0, limited = 0;
            while (!ct.IsCancellationRequested)
            {
                tries++;
                using HttpRequestMessage request = new(HttpMethod.Post, "api/v1/applications")
                {
                    Content = JsonContent.Create(new { listingId = family.Listing, memberId = family.Member }),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", family.Token);
                request.Headers.Add("Idempotency-Key", key);

                HttpResponseMessage response;
                try
                {
                    response = await http.SendAsync(request, ct);
                }
                catch (HttpRequestException e)
                {
                    return new Outcome(false, Seconds(), tries, busy, limited, "no answer: " + e.Message);
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new Outcome(false, Seconds(), tries, busy, limited, "timed out");
                }

                using (response)
                {
                    if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
                    {
                        return new Outcome(true, Seconds(), tries, busy, limited, null);
                    }

                    string? type = await ProblemTypeAsync(response, ct);
                    bool isBusy = response.StatusCode == HttpStatusCode.ServiceUnavailable && type == Busy;
                    if (!isBusy && response.StatusCode != HttpStatusCode.TooManyRequests)
                    {
                        return new Outcome(false, Seconds(), tries, busy, limited,
                            string.Create(CultureInfo.InvariantCulture, $"{(int)response.StatusCode} {type ?? "(no problem type)"}"));
                    }

                    _ = isBusy ? busy++ : limited++;
                    TimeSpan wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(15);
                    TimeSpan jittered = wait * (0.5 + (RandomNumberGenerator.GetInt32(1000) / 1000.0));
                    if (Stopwatch.GetElapsedTime(began) + jittered > giveUp)
                    {
                        return new Outcome(false, Seconds(), tries, busy, limited, "still busy at --give-up");
                    }

                    await Task.Delay(jittered, ct);
                }
            }

            return new Outcome(false, Seconds(), tries, busy, limited, "stopped");

            double Seconds() => Stopwatch.GetElapsedTime(began).TotalSeconds;
        }
    }

    private static async Task<string?> ProblemTypeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using JsonDocument json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return json.RootElement.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Shorten(string line) => line.Length > 24 ? line[..12] + "..." : line;

    private sealed record Family(string Token, Guid Member, Guid Listing);

    private sealed record Outcome(bool Through, double Seconds, int Tries, int Busy, int Limited, string? Why);
}

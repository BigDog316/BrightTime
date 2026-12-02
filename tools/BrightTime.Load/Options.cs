using System.Globalization;

namespace BrightTime.Load;

internal static class Usage
{
    public const string Text = """
        BrightTime.Load finder  --web <url> [--api <url>] [--users 200] [--duration 60] [--warmup 10]
                                [--p95-ms 1000] [--p99-ms 3000] [--max-errors 0.001] [--api-key <key>]
                                [--connect <ip>]
        BrightTime.Load opening --api <url> --tokens <file> [--listing <id>] [--spread 0] [--give-up 600]
                                [--connect <ip>]

          --connect  connect to this address whatever the URL's host, keeping the name for TLS and
                     the tenant (curl's --resolve): 127.0.0.1 for kettle.localhost on Windows.

          finder   --users requests in flight at once, each starting the next as it ends, for
                   --duration seconds after --warmup seconds (ramping up, not counted). With --web,
                   the website's /search with random filters and /listings/{slug}; with --api, the
                   public API's /api/v1/public/listings and /listings/{slug}. Fails when any kind's
                   p95 or p99 is over its limit, when more than --max-errors of requests failed
                   (5xx or no answer), or when any was rate limited (429): raise the limits for the
                   run or send a partner --api-key with a high enough rate.

          opening  every line of --tokens is "<access token>,<member id>[,<listing id>]"; each
                   family applies (POST /api/v1/applications with its own Idempotency-Key), all at
                   once or spread over --spread seconds, and tries again after Retry-After when told
                   the county is busy (503 registration.busy). Fails when any family got another
                   error or hadn't got through after --give-up seconds.
        """;
}

internal sealed class UsageException : Exception
{
    public UsageException()
    {
    }

    public UsageException(string message)
        : base(message)
    {
    }

    public UsageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The run's <c>--name value</c> pairs.</summary>
internal sealed class Options
{
    private readonly Dictionary<string, string> _values;

    private Options(Dictionary<string, string> values) => _values = values;

    public static Options Parse(ReadOnlySpan<string> args)
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            {
                throw new UsageException($"Expected --name value, not '{args[i]}'.");
            }

            values[args[i][2..]] = args[i + 1];
        }

        return new Options(values);
    }

    public string? Text(string name) => _values.TryGetValue(name, out string? value) && value.Length > 0 ? value : null;

    public Uri? Url(string name)
    {
        if (Text(name) is not { } text)
        {
            return null;
        }

        return Uri.TryCreate(text.EndsWith('/') ? text : text + "/", UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https"
            ? uri
            : throw new UsageException($"--{name} must be an http or https address.");
    }

    public System.Net.IPAddress? Address(string name) =>
        Text(name) is not { } text ? null
        : System.Net.IPAddress.TryParse(text, out System.Net.IPAddress? address) ? address
        : throw new UsageException($"--{name} must be an IP address.");

    public int Whole(string name, int otherwise, int min = 1) =>
        Text(name) is not { } text ? otherwise
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value >= min ? value
        : throw new UsageException($"--{name} must be a whole number of at least {min}.");

    public double Number(string name, double otherwise) =>
        Text(name) is not { } text ? otherwise
        : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value >= 0 ? value
        : throw new UsageException($"--{name} must be a number of at least 0.");
}

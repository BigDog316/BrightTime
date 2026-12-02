using System.Globalization;
using BrightTime.Load;

// The load tool (D155). Two runs:
//
//   finder   N people searching at once: the website's search and listing pages and the public
//            API's, a mix of filters, for a while; latency percentiles and errors by kind.
//   opening  the August opening: families (one access token each) applying at once, trying
//            again when told to; how long each took and whether anyone was lost.
//
// Exit code 0 when the run met its thresholds, 1 when it didn't, 2 for a usage mistake.
// docs/technical/operations.md ("Load testing") has the runs and what to look for.
if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage.Text);
    return args.Length == 0 ? 2 : 0;
}

try
{
    Options options = Options.Parse(args.AsSpan(1));
    using CancellationTokenSource stop = new();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Cancel();
    };

    return args[0] switch
    {
        "finder" => await FinderRun.RunAsync(options, stop.Token),
        "opening" => await OpeningRun.RunAsync(options, stop.Token),
        _ => throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"No run called '{args[0]}'.")),
    };
}
catch (UsageException e)
{
    await Console.Error.WriteLineAsync(e.Message);
    await Console.Error.WriteLineAsync(string.Empty);
    await Console.Error.WriteLineAsync(Usage.Text);
    return 2;
}

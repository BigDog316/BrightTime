using System.Globalization;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Identity.Rights;

namespace BrightTime.Jobs;

/// <summary>
/// <c>BrightTime.Jobs replay-erasures [--ledger &lt;folder&gt;] [--since &lt;time&gt;]</c> (D173): after
/// restoring a backup, books every deletion in the erasure ledger that the restored database
/// doesn't have as completed, then exits. Started as the worker is, with its configuration; the
/// ledger is <c>Privacy:ErasureLedger</c> unless given. Run it before the web and API hosts start,
/// then start the worker, which erases them. Exit codes: 0 done, 1 the ledger can't be read, 2 usage.
/// </summary>
internal static partial class ReplayErasuresCommand
{
    public const string Verb = "replay-erasures";

    private const string Usage = "Usage: BrightTime.Jobs replay-erasures [--ledger <folder>] [--since <ISO 8601 time>]";

    public static async Task<int> RunAsync(IServiceProvider services, IConfiguration configuration, string[] args)
    {
        ILogger logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("replay-erasures");
        string? path = Arg("--ledger") ?? configuration[ErasureLedgerRegistration.PathKey];
        DateTimeOffset? since = null;
        if (Arg("--since") is { } given)
        {
            if (!DateTimeOffset.TryParse(given, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at))
            {
                await Console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
            }

            since = at;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            await Console.Error.WriteLineAsync(Usage + $" (or set {ErasureLedgerRegistration.PathKey})").ConfigureAwait(false);
            return 2;
        }

        IReadOnlyList<ErasureRecord> records;
        try
        {
            records = FolderErasureLedger.Read(path);
        }
        catch (ErasureLedgerException ex)
        {
            LogRefused(logger, ex.Message);
            return 1;
        }

        IReadOnlyList<ErasureRecord> chosen = since is { } from ? [.. records.Where(r => r.CompletedAt > from)] : records;
        ErasureReplayResult result = await ErasureReplay.ReplayAsync(services.GetRequiredService<IServiceScopeFactory>(), chosen, CancellationToken.None)
            .ConfigureAwait(false);
        foreach ((ErasureRecord record, ReplayedDeletion outcome) in result.Records.Where(r => r.Outcome == ReplayedDeletion.Booked))
        {
            LogBooked(logger, record.RequestId, record.TenantId, record.CompletedAt);
        }

        int booked = result.Count(ReplayedDeletion.Booked);
        int already = result.Count(ReplayedDeletion.AlreadyErased);
        int absent = result.Count(ReplayedDeletion.NoAccount);
        LogDone(logger, records.Count, chosen.Count, booked, already, absent);
        return 0;

        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Refused, nothing changed: {Reason}")]
    private static partial void LogRefused(ILogger logger, string reason);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Deletion {RequestId} (tenant {TenantId}, done {CompletedAt:o}) was undone by the restore; booked to be erased again.")]
    private static partial void LogBooked(ILogger logger, Guid requestId, Guid tenantId, DateTimeOffset completedAt);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information,
        Message = "Deletions in the ledger: {InLedger}. Looked at: {Considered}. Booked to be erased again: {Booked}. Already erased here: {Already}. No account here: {Absent}. Start the worker to erase those booked.")]
    private static partial void LogDone(ILogger logger, int inLedger, int considered, int booked, int already, int absent);
}

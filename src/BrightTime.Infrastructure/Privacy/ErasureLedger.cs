using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BrightTime.Infrastructure.Privacy;

/// <summary>
/// A deletion carried out (D164), as the ledger keeps it (D173): ids and a time, no names. A
/// restore from before it brings the person back, and this is how they're found again.
/// </summary>
public sealed record ErasureRecord(Guid TenantId, Guid RequestId, Guid SubjectId, Guid RequestedBy, DateTimeOffset CompletedAt);

/// <summary>
/// Where every completed deletion is written down outside the database (D173), so that restoring
/// a backup, which rolls the database back, doesn't also roll back the record of who was erased.
/// </summary>
/// <remarks>
/// The worker records a deletion after every module has erased its part and before it marks the
/// request completed. If recording fails the job fails and runs again, so a deletion the database
/// calls completed is always in the ledger.
/// </remarks>
public interface IErasureLedger
{
    Task RecordAsync(ErasureRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets the records of deletions completed longer ago than the ledger keeps them (D176):
    /// past every backup a restore could start from. Returns how many.
    /// </summary>
    Task<int> PruneAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
}

/// <summary>
/// The ledger as a folder: one small JSON file per deletion, written once and never changed, so
/// the folder can be synced to storage off the host as the WAL archive is.
/// </summary>
public sealed class FolderErasureLedger : IErasureLedger
{
    private const int Version = 1;
    private const string StampFormat = "yyyyMMdd'T'HHmmss'Z'";
    private const int StampLength = 16;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public FolderErasureLedger(string path, int keepDays = ErasureLedgerRegistration.DefaultKeepDays)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(keepDays, 1);
        Path = System.IO.Path.GetFullPath(path);
        KeepDays = keepDays;
    }

    public string Path { get; }

    /// <summary>How many days a record is kept after its deletion completed.</summary>
    public int KeepDays { get; }

    /// <summary>
    /// Writes the record, flushed to disk, under a name of its own: written to a hidden file first
    /// and renamed, so a reader never sees half of one. A deletion already recorded isn't again.
    /// </summary>
    public async Task RecordAsync(ErasureRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        Directory.CreateDirectory(Path);
        if (Directory.EnumerateFiles(Path, $"*-{record.RequestId:N}.json").Any())
        {
            return;
        }

        string name = record.CompletedAt.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture) + $"-{record.RequestId:N}.json";
        string temporary = System.IO.Path.Combine(Path, "." + name + ".tmp");
        FileStream file = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        await using (file.ConfigureAwait(false))
        {
            await JsonSerializer.SerializeAsync(file, new Stored(Version, record.TenantId, record.RequestId, record.SubjectId, record.RequestedBy, record.CompletedAt),
                Json, cancellationToken).ConfigureAwait(false);
            // Opened write-through, so what the flush hands the OS goes on to the disk.
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        File.Move(temporary, System.IO.Path.Combine(Path, name), overwrite: true);
    }

    /// <summary>
    /// Deletes the records completed before <see cref="KeepDays"/> days ago, read from each file's
    /// name, which says when, rather than from the file's time, which a sync can change. A file
    /// whose name doesn't say is kept.
    /// </summary>
    public Task<int> PruneAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(Path))
        {
            return Task.FromResult(0);
        }

        DateTime before = now.UtcDateTime.AddDays(-KeepDays);
        int pruned = 0;
        foreach (string file in Directory.EnumerateFiles(Path, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = System.IO.Path.GetFileName(file);
            if (name.Length > StampLength
                && DateTime.TryParseExact(name[..StampLength], StampFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime completed)
                && completed < before)
            {
                File.Delete(file);
                pruned++;
            }
        }

        return Task.FromResult(pruned);
    }

    /// <summary>
    /// Every record in the folder, oldest first. A file that isn't one stops the read with its
    /// name: a ledger read in part could leave someone restored.
    /// </summary>
    public static IReadOnlyList<ErasureRecord> Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Directory.Exists(path))
        {
            throw new ErasureLedgerException($"There's no ledger folder {path}.");
        }

        List<ErasureRecord> records = [];
        foreach (string file in Directory.EnumerateFiles(path, "*.json").Where(f => !System.IO.Path.GetFileName(f).StartsWith('.')))
        {
            Stored? stored;
            try
            {
                stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(file), Json);
            }
            catch (JsonException ex)
            {
                throw new ErasureLedgerException($"{System.IO.Path.GetFileName(file)} isn't a ledger record: {ex.Message}");
            }

            if (stored is null || stored.Version != Version || stored.TenantId == Guid.Empty || stored.RequestId == Guid.Empty || stored.SubjectId == Guid.Empty)
            {
                throw new ErasureLedgerException($"{System.IO.Path.GetFileName(file)} isn't a version {Version} ledger record.");
            }

            records.Add(new ErasureRecord(stored.TenantId, stored.RequestId, stored.SubjectId, stored.RequestedBy, stored.CompletedAt));
        }

        return [.. records.OrderBy(r => r.CompletedAt).ThenBy(r => r.RequestId)];
    }

    private sealed record Stored(int Version, Guid TenantId, Guid RequestId, Guid SubjectId, Guid RequestedBy, DateTimeOffset CompletedAt);
}

/// <summary>No ledger: Development only, where there's no backup to restore.</summary>
public sealed partial class NoErasureLedger(ILogger<NoErasureLedger> logger) : IErasureLedger
{
    public Task RecordAsync(ErasureRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        LogNotKept(logger, record.RequestId);
        return Task.CompletedTask;
    }

    public Task<int> PruneAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => Task.FromResult(0);

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
        Message = "Deletion {RequestId} isn't in an erasure ledger: Privacy:ErasureLedger isn't set. A restore would bring the person back.")]
    private static partial void LogNotKept(ILogger logger, Guid requestId);
}

/// <summary>The ledger can't be read, so nothing was changed.</summary>
public sealed class ErasureLedgerException : Exception
{
    public ErasureLedgerException()
    {
    }

    public ErasureLedgerException(string message) : base(message)
    {
    }

    public ErasureLedgerException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

public static class ErasureLedgerRegistration
{
    public const string PathKey = "Privacy:ErasureLedger";

    public const string KeepDaysKey = "Privacy:ErasureLedgerDays";

    public const string BackupDaysKey = "Privacy:BackupRetentionDays";

    /// <summary>The backups' 14 days and a month more (D176).</summary>
    public const int DefaultKeepDays = 44;

    /// <summary>How long a base backup and its WAL are kept until Q4's backup period is set (operations.md).</summary>
    public const int DefaultBackupDays = 14;

    /// <summary>
    /// The worker's ledger, a folder from <c>Privacy:ErasureLedger</c>. Required outside
    /// Development: without it a restore brings back everyone deleted since the backup.
    /// </summary>
    public static IServiceCollection AddErasureLedger(this IServiceCollection services, IConfiguration configuration, bool development)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        int keepDays = KeepDays(configuration);
        string? path = configuration[PathKey];
        if (!string.IsNullOrWhiteSpace(path))
        {
            services.AddSingleton<IErasureLedger>(new FolderErasureLedger(path, keepDays));
        }
        else if (development)
        {
            services.AddSingleton<IErasureLedger, NoErasureLedger>();
        }
        else
        {
            throw new InvalidOperationException(
                $"{PathKey} is required outside Development: a folder, kept off the host like the WAL archive, where completed deletions are written down (D173).");
        }

        return services;
    }

    /// <summary>
    /// <c>Privacy:ErasureLedgerDays</c> (44), refused unless it's more than
    /// <c>Privacy:BackupRetentionDays</c> (14): a record forgotten while a backup from before its
    /// deletion can still be restored leaves that person to come back with the restore.
    /// </summary>
    public static int KeepDays(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        int keep = configuration.GetValue(KeepDaysKey, DefaultKeepDays);
        int backups = configuration.GetValue(BackupDaysKey, DefaultBackupDays);
        if (backups < 1)
        {
            throw new InvalidOperationException($"{BackupDaysKey} is {backups}; it's how many days a base backup and its WAL are kept, 1 or more.");
        }

        return keep > backups
            ? keep
            : throw new InvalidOperationException(
                $"{KeepDaysKey} is {keep}, which must be more than {BackupDaysKey} ({backups}): a deletion the ledger forgets while a backup " +
                "from before it can still be restored comes back with that restore (D176).");
    }
}

using BrightTime.Infrastructure.Privacy;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Infrastructure.Retention;

/// <summary>How long the worker's own bookkeeping is kept (<c>Retention:*</c>, D176).</summary>
public sealed record PlatformRetentionOptions(int OutboxDays, int JobDays)
{
    public const string Section = "Retention";

    public static readonly PlatformRetentionOptions Default = new(30, 30);
}

/// <summary>What one run forgot.</summary>
public sealed record PlatformPruned(long OutboxMessages, long Jobs, int LedgerRecords);

/// <summary>
/// Forgets the worker's bookkeeping once a day, for every tenant at once (D176): outbox messages
/// dispatched more than <c>Retention:OutboxDays</c> ago (30), jobs that succeeded or were
/// cancelled more than <c>Retention:JobDays</c> ago (30), and erasure-ledger records older than
/// the ledger keeps them.
/// </summary>
/// <remarks>
/// A message never dispatched and a job that died are kept, however old: each is a failure
/// someone has to look at, and the readiness probe counts dead jobs. Each batch is its own
/// statement, so the dispatcher and the job claim, which skip locked rows, aren't held up.
/// </remarks>
public sealed partial class PlatformRetention(
    NpgsqlDataSource dataSource, IErasureLedger ledger, PlatformRetentionOptions options, IClock clock, ILogger<PlatformRetention> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public async Task<PlatformPruned> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.UtcNow;
        long outbox = await DeleteAsync(
            """
            delete from platform.outbox_message o
             using (select id from platform.outbox_message where processed_at < @before limit @batch) old
             where o.id = old.id
            """, now.AddDays(-options.OutboxDays), cancellationToken).ConfigureAwait(false);
        long jobs = await DeleteAsync(
            """
            delete from platform.job j
             using (select id from platform.job
                     where state in ('succeeded', 'cancelled') and completed_at < @before limit @batch) old
             where j.id = old.id
            """, now.AddDays(-options.JobDays), cancellationToken).ConfigureAwait(false);
        int records = await ledger.PruneAsync(now, cancellationToken).ConfigureAwait(false);

        PlatformPruned pruned = new(outbox, jobs, records);
        if (outbox + jobs + records > 0)
        {
            LogPruned(logger, outbox, jobs, records);
        }

        return pruned;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(Interval);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or UnauthorizedAccessException && !stoppingToken.IsCancellationRequested)
            {
                // What wasn't forgotten today is tomorrow; the error is logged so a run of them is noticed.
                LogFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task<long> DeleteAsync(string sql, DateTimeOffset before, CancellationToken ct)
    {
        long total = 0;
        int deleted;
        do
        {
            await using NpgsqlCommand command = dataSource.CreateCommand(sql);
            command.Parameters.Add(new NpgsqlParameter("before", before));
            command.Parameters.Add(new NpgsqlParameter("batch", RetentionBatches.Size));
            deleted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted >= RetentionBatches.Size);

        return total;
    }

    [LoggerMessage(EventId = 5111, Level = LogLevel.Information,
        Message = "Forgot {Outbox} dispatched outbox message(s), {Jobs} finished job(s) and {Ledger} erasure-ledger record(s).")]
    private static partial void LogPruned(ILogger logger, long outbox, long jobs, int ledger);

    [LoggerMessage(EventId = 5112, Level = LogLevel.Error, Message = "Forgetting old bookkeeping failed; it runs again tomorrow.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

public static class PlatformRetentionRegistration
{
    /// <summary>The worker's daily prune of its own bookkeeping, from <c>Retention:OutboxDays</c> and <c>Retention:JobDays</c>.</summary>
    public static IServiceCollection AddPlatformRetention(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        PlatformRetentionOptions options = new(
            Days(configuration, "OutboxDays", PlatformRetentionOptions.Default.OutboxDays),
            Days(configuration, "JobDays", PlatformRetentionOptions.Default.JobDays));
        services.AddSingleton(options);
        services.AddSingleton<PlatformRetention>();
        services.AddHostedService(sp => sp.GetRequiredService<PlatformRetention>());
        return services;
    }

    private static int Days(IConfiguration configuration, string name, int fallback)
    {
        int days = configuration.GetValue($"{PlatformRetentionOptions.Section}:{name}", fallback);
        return days >= 1
            ? days
            : throw new InvalidOperationException($"{PlatformRetentionOptions.Section}:{name} is {days}; it's a number of days, 1 or more.");
    }
}

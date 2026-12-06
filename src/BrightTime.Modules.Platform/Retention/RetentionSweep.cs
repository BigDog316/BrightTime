using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Retention;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Platform.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Modules.Platform.Retention;

/// <summary>A tenant's period for one data class (<c>platform.retention_policy</c>).</summary>
public sealed record RetentionPeriod(string DataClass, int RetainDays, string Action);

/// <summary>
/// Each tenant's nightly retention sweep (Q4, D176): every data class a module can prune, and the
/// tenant's policy gives a period, loses its rows from before that period. Then the next night's
/// sweep is booked.
/// </summary>
/// <remarks>
/// A class the policy doesn't name is kept. Only <c>delete</c> is carried out; a class set to
/// anonymise or archive is skipped, with a warning, until that's built. What was deleted is
/// audited once per sweep, as counts.
/// </remarks>
public sealed partial class RetentionSweepHandler(
    PlatformDbContext db, ITenantContext tenant, IClock clock, IAuditWriter audit, IEnumerable<IRetentionPruner> pruners,
    IEnumerable<ITenantUpkeep> upkeep, ILogger<RetentionSweepHandler> logger) : IJobHandler
{
    public static string JobType => "platform.retention_sweep";

    public const string PrunedAction = "retention.pruned";

    public const string DeleteAction = "delete";

    /// <summary>The time, in the county's zone, the sweep runs each night.</summary>
    public static readonly TimeOnly At = new(3, 30);

    /// <summary>One sweep per tenant waits at a time.</summary>
    public static string KeyFor(TenantId tenant) => $"{JobType}:{tenant.Value:N}";

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await SweepAsync(bookNext: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Prunes each class the tenant's policy gives a period; returns how many rows each lost.</summary>
    public async Task<IReadOnlyDictionary<string, long>> SweepAsync(bool bookNext, CancellationToken cancellationToken = default)
    {
        Guid id = tenant.TenantId.Value;
        (List<RetentionPeriod> periods, string? zoneName) = await db.InTransactionAsync(async ct => (
            await db.Database.SqlQuery<RetentionPeriod>(
                $"""
                 select data_class as "DataClass", retain_days as "RetainDays", action as "Action"
                   from platform.retention_policy where tenant_id = {id}
                 """).ToListAsync(ct).ConfigureAwait(false),
            await db.Database.SqlQuery<string>($"select timezone as \"Value\" from platform.tenant where id = {id}")
                .FirstOrDefaultAsync(ct).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);

        DateTimeOffset now = clock.UtcNow;
        Dictionary<string, long> pruned = new(StringComparer.Ordinal);
        foreach (IRetentionPruner pruner in pruners)
        {
            RetentionPeriod? period = periods.Find(p => p.DataClass == pruner.DataClass);
            if (period is null)
            {
                continue;
            }

            if (period.Action != DeleteAction)
            {
                LogNotBuilt(logger, id, period.DataClass, period.Action);
                continue;
            }

            pruned[pruner.DataClass] = await pruner.PruneAsync(now.AddDays(-period.RetainDays), cancellationToken).ConfigureAwait(false);
        }

        // Derived lists no period governs, rebuilt from what they're derived from (D197).
        foreach (ITenantUpkeep task in upkeep)
        {
            pruned[task.Name] = await task.RunAsync(cancellationToken).ConfigureAwait(false);
        }

        TimeZoneInfo zone = zoneName is not null && TimeZoneInfo.TryFindSystemTimeZoneById(zoneName, out TimeZoneInfo? found) ? found : TimeZoneInfo.Utc;
        await db.InTransactionAsync(async ct =>
        {
            if (pruned.Values.Any(n => n > 0))
            {
                await audit.RecordInTransactionAsync(db, new AuditAccess
                {
                    Action = PrunedAction,
                    SubjectKind = "retention",
                    Detail = pruned.Where(p => p.Value > 0).ToDictionary(p => p.Key, p => p.Value.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal),
                }, ct).ConfigureAwait(false);
            }

            if (bookNext)
            {
                await db.EnqueueJobAsync(new JobRequest
                {
                    JobType = JobType,
                    TenantId = tenant.TenantId,
                    UniqueKey = KeyFor(tenant.TenantId),
                    RunAfter = NextRun(now, zone),
                }, ct).ConfigureAwait(false);
            }

            return 0;
        }, cancellationToken).ConfigureAwait(false);

        return pruned;
    }

    /// <summary>The next <see cref="At"/> in the county's zone after <paramref name="now"/>, in UTC.</summary>
    public static DateTimeOffset NextRun(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        DateTime local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        DateTime next = local.Date.Add(At.ToTimeSpan());
        if (next <= local)
        {
            next = next.AddDays(1);
        }

        // A clock change can skip the time; then take the hour after.
        while (zone.IsInvalidTime(next))
        {
            next = next.AddHours(1);
        }

        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUniversalTime();
    }

    [LoggerMessage(EventId = 2601, Level = LogLevel.Warning,
        Message = "Tenant {Tenant} sets {DataClass} to {Action} when its period is up, which isn't built; nothing of it was changed.")]
    private static partial void LogNotBuilt(ILogger logger, Guid tenant, string dataClass, string action);
}

/// <summary>
/// Books each tenant's retention sweep to run now when the worker starts. A sweep already waiting
/// for its night absorbs the booking, so a restart runs it at most once more.
/// </summary>
public sealed partial class RetentionSweepScheduler(IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<RetentionSweepScheduler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (Guid tenant in await TenantsAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                await BookAsync(scope.ServiceProvider, new TenantId(tenant), stoppingToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One tenant's failure must not stop the others'; the next start tries again.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogFailed(logger, tenant, ex.GetType().Name);
            }
        }
    }

    /// <summary>Books the tenant's sweep to run now, unless one is already waiting.</summary>
    public static Task<bool> BookAsync(IServiceProvider services, TenantId tenant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<TenantContext>().SetTenant(tenant, TimeZoneInfo.Utc, Locale.Default);
        PlatformDbContext db = services.GetRequiredService<PlatformDbContext>();
        return db.InTransactionAsync(ct => db.EnqueueJobAsync(new JobRequest
        {
            JobType = RetentionSweepHandler.JobType,
            TenantId = tenant,
            UniqueKey = RetentionSweepHandler.KeyFor(tenant),
        }, ct), cancellationToken);
    }

    private async Task<List<Guid>> TenantsAsync(CancellationToken ct)
    {
        // The jobs login sees every tenant's domains without a tenant, and no tenant row; a tenant
        // with no domain has no visitors to keep data about.
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using NpgsqlCommand command = new("select distinct tenant_id from platform.tenant_domain", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        List<Guid> tenants = [];
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            tenants.Add(reader.GetGuid(0));
        }

        return tenants;
    }

    [LoggerMessage(EventId = 2602, Level = LogLevel.Error, Message = "Booking the retention sweep failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

public static class RetentionJobs
{
    /// <summary>The nightly per-tenant sweep and its booking at the worker's start. Modules add their pruners with <c>AddRetentionPruner</c>.</summary>
    public static IServiceCollection AddRetentionJobs(this IServiceCollection services)
    {
        services.AddJobHandler<RetentionSweepHandler>();
        services.AddHostedService<RetentionSweepScheduler>();
        return services;
    }
}

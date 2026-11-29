using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Modules.Workforce.Gigs;

/// <summary>
/// The nightly assignment sweep (D132, M6's acceptance test): just after midnight in the county's
/// time, every active assignment's gates are checked again, and those that no longer hold are
/// suspended, so a clearance or course that ran out yesterday takes the mentor off the gig by
/// morning with nobody acting. Then the next night's sweep is booked.
/// </summary>
/// <remarks>
/// Clearances and courses are judged by their dates, not by the clearance sweep's later marking
/// of them as expired, so this needn't wait for it.
/// </remarks>
public sealed class AssignmentSweepHandler(WorkforceDbContext db, TenantContext tenant, IClock clock, Assignments assignments) : IJobHandler
{
    public static string JobType => "workforce.assignment_sweep";

    /// <summary>The time, in the county's zone, the sweep runs each night: a quarter past midnight.</summary>
    public static readonly TimeOnly At = new(0, 15);

    /// <summary>One sweep per tenant waits at a time.</summary>
    public static string KeyFor(TenantId tenant) => $"{JobType}:{tenant.Value:N}";

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await SweepAsync(bookNext: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Suspends the assignments whose gates no longer hold; returns how many.</summary>
    public async Task<int> SweepAsync(bool bookNext, CancellationToken cancellationToken = default)
    {
        // Jobs run in UTC; the county's days, and so its clearances' and courses' expiry, are in its own zone.
        TimeZoneInfo zone = await ZoneAsync(cancellationToken).ConfigureAwait(false);
        tenant.SetTenant(tenant.TenantId, zone, tenant.Locale);
        int suspended = await assignments.SuspendLapsedAsync(cancellationToken).ConfigureAwait(false);
        if (bookNext)
        {
            await db.InTransactionAsync(ct => db.EnqueueJobAsync(new JobRequest
            {
                JobType = JobType,
                TenantId = tenant.TenantId,
                UniqueKey = KeyFor(tenant.TenantId),
                RunAfter = NextRun(clock.UtcNow, zone),
            }, ct), cancellationToken).ConfigureAwait(false);
        }

        return suspended;
    }

    private Task<TimeZoneInfo> ZoneAsync(CancellationToken cancellationToken) =>
        db.InTransactionAsync(async ct =>
        {
            Guid id = tenant.TenantId.Value;
            string? name = await db.Database.SqlQuery<string>($"select timezone as \"Value\" from platform.tenant where id = {id}")
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return name is not null && TimeZoneInfo.TryFindSystemTimeZoneById(name, out TimeZoneInfo? zone) ? zone : TimeZoneInfo.Utc;
        }, cancellationToken);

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

        // A clock change can skip the time; then take the moment after it.
        while (zone.IsInvalidTime(next))
        {
            next = next.AddHours(1);
        }

        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUniversalTime();
    }
}

/// <summary>
/// Books each tenant's assignment sweep when the worker starts. A sweep already waiting absorbs the
/// booking, so a restart doesn't run it twice in a night.
/// </summary>
public sealed partial class AssignmentSweepScheduler(IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<AssignmentSweepScheduler> logger) : BackgroundService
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
        WorkforceDbContext db = services.GetRequiredService<WorkforceDbContext>();
        return db.InTransactionAsync(ct => db.EnqueueJobAsync(new JobRequest
        {
            JobType = AssignmentSweepHandler.JobType,
            TenantId = tenant,
            UniqueKey = AssignmentSweepHandler.KeyFor(tenant),
        }, ct), cancellationToken);
    }

    private async Task<List<Guid>> TenantsAsync(CancellationToken ct)
    {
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

    [LoggerMessage(EventId = 4601, Level = LogLevel.Error, Message = "Booking the assignment sweep failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

public static class AssignmentJobs
{
    /// <summary>The nightly assignment sweep and its booking at the worker's start (D132).</summary>
    public static IServiceCollection AddAssignmentJobs(this IServiceCollection services)
    {
        services.AddJobHandler<AssignmentSweepHandler>();
        services.AddHostedService<AssignmentSweepScheduler>();
        return services;
    }
}

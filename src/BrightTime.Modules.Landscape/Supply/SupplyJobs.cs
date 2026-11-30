using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Modules.Landscape.Supply;

/// <summary>
/// The nightly working-out of supply against need (D141): at two in the morning in the county's
/// time, the programs running are counted against the census for the new day, then the next
/// night's is booked.
/// </summary>
public sealed class SupplyJobHandler(LandscapeDbContext db, TenantContext tenant, IClock clock, SupplyAndNeed supply) : IJobHandler
{
    public static string JobType => "landscape.supply";

    /// <summary>The time, in the county's zone, it runs each night.</summary>
    public static readonly TimeOnly At = new(2, 0);

    /// <summary>One waits per tenant at a time.</summary>
    public static string KeyFor(TenantId tenant) => $"{JobType}:{tenant.Value:N}";

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await RunAsync(bookNext: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Works supply out for the county's today; returns the rows written.</summary>
    public async Task<int> RunAsync(bool bookNext, CancellationToken cancellationToken = default)
    {
        // Jobs run in UTC; the county's today is in its own zone.
        TimeZoneInfo zone = await ZoneAsync(cancellationToken).ConfigureAwait(false);
        tenant.SetTenant(tenant.TenantId, zone, tenant.Locale);
        int rows = await supply.ComputeAsync(cancellationToken).ConfigureAwait(false);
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

        return rows;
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
/// Books each tenant's working-out when the worker starts, to run at once: a county that has never
/// had one gets it now rather than tonight. One already waiting absorbs the booking.
/// </summary>
public sealed partial class SupplyJobScheduler(IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<SupplyJobScheduler> logger) : BackgroundService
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

    /// <summary>Books the tenant's working-out to run now, unless one is already waiting.</summary>
    public static Task<bool> BookAsync(IServiceProvider services, TenantId tenant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<TenantContext>().SetTenant(tenant, TimeZoneInfo.Utc, Locale.Default);
        LandscapeDbContext db = services.GetRequiredService<LandscapeDbContext>();
        return db.InTransactionAsync(ct => db.EnqueueJobAsync(new JobRequest
        {
            JobType = SupplyJobHandler.JobType,
            TenantId = tenant,
            UniqueKey = SupplyJobHandler.KeyFor(tenant),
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

    [LoggerMessage(EventId = 4701, Level = LogLevel.Error, Message = "Booking the supply working-out failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

public static class SupplyJobs
{
    /// <summary>The nightly working-out of supply against need and its booking at the worker's start (D141).</summary>
    public static IServiceCollection AddSupplyJobs(this IServiceCollection services)
    {
        services.AddScoped<SupplyAndNeed>();
        services.AddJobHandler<SupplyJobHandler>();
        services.AddHostedService<SupplyJobScheduler>();
        return services;
    }
}

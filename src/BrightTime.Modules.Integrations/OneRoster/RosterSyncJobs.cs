using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Modules.Integrations.OneRoster;

/// <summary>
/// Runs a connection's roster sync (D160): each night at <see cref="At"/> in the county's time, and
/// when an organiser asks. A nightly run books the next night's while the connection is still a
/// OneRoster connection that's on; one switched off simply stops.
/// </summary>
public sealed class RosterSyncHandler(IntegrationsDbContext db, TenantContext tenant, IClock clock, RosterSync sync) : IJobHandler
{
    public static string JobType => "integration.roster_sync";

    /// <summary>Half past four in the morning, after the other night jobs and before the day starts.</summary>
    public static readonly TimeOnly At = new(4, 30);

    /// <summary>What the job carries: identifiers only.</summary>
    public sealed record Request(Guid ConnectionId, bool Nightly, Guid? RequestedBy);

    /// <summary>The nightly run and the asked-for one are kept apart, so asking never absorbs tonight's.</summary>
    public static string KeyFor(Guid connectionId, bool nightly) => nightly ? $"{JobType}:{connectionId:N}" : $"{JobType}:{connectionId:N}:now";

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Request request = context.ReadPayload<Request>();
        TimeZoneInfo zone = await ZoneAsync(cancellationToken).ConfigureAwait(false);
        tenant.SetTenant(tenant.TenantId, zone, tenant.Locale);

        await sync.RunAsync(request.ConnectionId, request.RequestedBy, cancellationToken).ConfigureAwait(false);

        if (request.Nightly)
        {
            await db.InTransactionAsync(async ct =>
            {
                Guid id = request.ConnectionId;
                bool still = await db.Database.SqlQuery<int>(
                        $"select 1 as \"Value\" from integration.district_connection where id = {id} and is_enabled and provider = any({DistrictProviders.Syncing})")
                    .AnyAsync(ct).ConfigureAwait(false);
                return still && await RosterSync.BookNightlyAsync(db, tenant.TenantId, id, NextRun(clock.UtcNow, zone), ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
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
/// Books the nightly sync of every OneRoster connection that's on when the worker starts, for
/// tonight: one already waiting absorbs it, so a restart never adds a run.
/// </summary>
public sealed partial class RosterSyncScheduler(IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<RosterSyncScheduler> logger)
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

    /// <summary>Books tonight's sync for each of the tenant's OneRoster connections that's on; returns how many were booked.</summary>
    public static async Task<int> BookAsync(IServiceProvider services, TenantId tenant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        TenantContext context = services.GetRequiredService<TenantContext>();
        context.SetTenant(tenant, TimeZoneInfo.Utc, Locale.Default);
        IntegrationsDbContext db = services.GetRequiredService<IntegrationsDbContext>();
        IClock clock = services.GetRequiredService<IClock>();
        return await db.InTransactionAsync(async ct =>
        {
            Guid id = tenant.Value;
            string? name = await db.Database.SqlQuery<string>($"select timezone as \"Value\" from platform.tenant where id = {id}")
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            TimeZoneInfo zone = name is not null && TimeZoneInfo.TryFindSystemTimeZoneById(name, out TimeZoneInfo? z) ? z : TimeZoneInfo.Utc;
            List<Guid> connections = await db.Database.SqlQuery<Guid>(
                    $"select id as \"Value\" from integration.district_connection where is_enabled and provider = any({DistrictProviders.Syncing}) order by id")
                .ToListAsync(ct).ConfigureAwait(false);
            int booked = 0;
            foreach (Guid connection in connections)
            {
                if (await RosterSync.BookNightlyAsync(db, tenant, connection, RosterSyncHandler.NextRun(clock.UtcNow, zone), ct).ConfigureAwait(false))
                {
                    booked++;
                }
            }

            return booked;
        }, cancellationToken).ConfigureAwait(false);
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

    [LoggerMessage(EventId = 5303, Level = LogLevel.Error, Message = "Booking the roster syncs failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

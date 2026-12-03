using System.Globalization;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Modules.Integrations.Districts;

/// <summary>
/// The nightly look at district agreements (D158), a quarter past midnight in the county's time.
/// A connection whose agreement has run out is switched off, audited, and the county's organisers
/// who look after connections are told; one whose agreement runs out within
/// <see cref="WarningDays"/> days is warned about, once for that date. A lapsed connection's data
/// is removed, and every connection's is aged (D161, <see cref="DistrictDataRetention"/>). Then the
/// next night's is booked. It runs whether or not the county's flag is on: switching off and
/// removing data are always safe.
/// </summary>
public sealed class DistrictAgreementSweepHandler(
    IntegrationsDbContext db, TenantContext tenant, IClock clock, DistrictConnections connections, IIdentityQueries identity,
    DistrictDataRetention retention) : IJobHandler
{
    public static string JobType => "integration.district_agreements";

    /// <summary>The notification kind (<c>ck_notification_kind</c>).</summary>
    public const string Kind = "district_agreement";

    /// <summary>The time, in the county's zone, it runs each night.</summary>
    public static readonly TimeOnly At = new(0, 15);

    public const int WarningDays = 30;

    /// <summary>One waits per tenant at a time.</summary>
    public static string KeyFor(TenantId tenant) => $"{JobType}:{tenant.Value:N}";

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await SweepAsync(bookNext: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Switches off what has run out and warns of what soon will; returns how many of each.</summary>
    public async Task<(int Lapsed, int Warned)> SweepAsync(bool bookNext, CancellationToken cancellationToken = default)
    {
        // Jobs run in UTC; agreements run out by the county's days.
        TimeZoneInfo zone = await ZoneAsync(cancellationToken).ConfigureAwait(false);
        tenant.SetTenant(tenant.TenantId, zone, tenant.Locale);
        DateOnly today = clock.TodayIn(zone);

        IReadOnlyList<DistrictConnectionRow> lapsed = await connections.SwitchOffLapsedAsync(today, cancellationToken).ConfigureAwait(false);
        foreach (DistrictConnectionRow row in lapsed)
        {
            await retention.PurgeAsync(row.Id, DistrictDataReasons.AgreementLapsed, null, cancellationToken).ConfigureAwait(false);
        }

        await retention.AgeAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DistrictConnectionRow> expiring = await connections.ExpiringAsync(today, today.AddDays(WarningDays), cancellationToken).ConfigureAwait(false);
        if (lapsed.Count > 0 || expiring.Count > 0)
        {
            await db.InTransactionAsync(async ct =>
            {
                IReadOnlyList<Guid> organisers = await identity.GetUsersWithPermissionAsync(DistrictConnections.ConfigurePermission, ct).ConfigureAwait(false);
                foreach (Guid organiser in organisers)
                {
                    foreach (DistrictConnectionRow row in lapsed)
                    {
                        await TellAsync(organiser, row, "lapsed", ct).ConfigureAwait(false);
                    }

                    foreach (DistrictConnectionRow row in expiring)
                    {
                        await TellAsync(organiser, row, "expiring", ct).ConfigureAwait(false);
                    }
                }

                return 0;
            }, cancellationToken).ConfigureAwait(false);
        }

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

        return (lapsed.Count, expiring.Count);
    }

    // Once for each organiser, connection and expiry date: a retried sweep, or the next night's, says nothing twice.
    private Task TellAsync(Guid organiser, DistrictConnectionRow row, string notice, CancellationToken ct)
    {
        DateOnly expires = row.AgreementExpiresOn!.Value;
        return db.PublishAsync(tenant.TenantId, new NotificationRequested(
            organiser, Kind, "notify.district." + notice,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["name"] = row.Name,
                ["date"] = expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            },
            "/organiser/districts",
            $"district.{notice}:{row.Id:N}:{expires.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:{organiser:N}"), ct);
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
/// Books each tenant's sweep when the worker starts, to run at once: a connection whose agreement
/// ran out while the worker was down is switched off now, not tonight. One already waiting absorbs
/// the booking.
/// </summary>
public sealed partial class DistrictAgreementSweepScheduler(IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<DistrictAgreementSweepScheduler> logger)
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
        IntegrationsDbContext db = services.GetRequiredService<IntegrationsDbContext>();
        return db.InTransactionAsync(ct => db.EnqueueJobAsync(new JobRequest
        {
            JobType = DistrictAgreementSweepHandler.JobType,
            TenantId = tenant,
            UniqueKey = DistrictAgreementSweepHandler.KeyFor(tenant),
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

    [LoggerMessage(EventId = 4911, Level = LogLevel.Error, Message = "Booking the district agreement sweep failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

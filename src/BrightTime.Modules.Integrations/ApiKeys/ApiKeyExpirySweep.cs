using System.Globalization;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Modules.Integrations.ApiKeys;

/// <summary>
/// The nightly look at partners' API keys (D205), twenty past midnight in the county's time. The
/// county's organisers who look after keys are told of each key that's on (enabled, not revoked)
/// and runs out within <see cref="ReminderDays"/> days, once for that last day; and of each that
/// ran out in the last <see cref="LapsedWithinDays"/> days, once. A key with a contact address has
/// an email booked for each too (D206, <see cref="ApiKeyExpiryMail"/>), which the key's row stops
/// from being sent twice. Nothing is switched off: a key that has run out is refused where it's
/// checked, and works again with a later date. Then the next night's is booked.
/// </summary>
public sealed class ApiKeyExpirySweepHandler(
    IntegrationsDbContext db, TenantContext tenant, IClock clock, IApiClientDirectory clients, IIdentityQueries identity) : IJobHandler
{
    public static string JobType => "integration.api_key_expiry";

    /// <summary>The notification kind (<c>ck_notification_kind</c>).</summary>
    public const string Kind = "api_key_expiry";

    /// <summary>Who looks after the public API's keys (Identity's <c>api_clients.manage</c>).</summary>
    public const string ManagePermission = "api_clients.manage";

    /// <summary>The time, in the county's zone, it runs each night.</summary>
    public static readonly TimeOnly At = new(0, 20);

    /// <summary>How many days before a key's last day the organisers are told, as the console says.</summary>
    public const int ReminderDays = ApiKeyExpiry.ReminderDays;

    /// <summary>
    /// How long after a key ran out the organisers can still be told of it: a worker that was down
    /// on the night still tells them, and a key long run out isn't news.
    /// </summary>
    public const int LapsedWithinDays = 7;

    /// <summary>One waits per tenant at a time.</summary>
    public static string KeyFor(TenantId tenant) => $"{JobType}:{tenant.Value:N}";

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await SweepAsync(bookNext: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tells of keys that soon run out and that just have; returns how many of each.</summary>
    public async Task<(int Lapsed, int Expiring)> SweepAsync(bool bookNext, CancellationToken cancellationToken = default)
    {
        // Jobs run in UTC; keys run out by the county's days.
        TimeZoneInfo zone = await ZoneAsync(cancellationToken).ConfigureAwait(false);
        tenant.SetTenant(tenant.TenantId, zone, tenant.Locale);
        DateOnly today = clock.TodayIn(zone);

        List<(ApiClientSummary Client, DateOnly Last)> on = [.. (await clients.ListClientsAsync(cancellationToken).ConfigureAwait(false))
            .Where(c => c.IsOn && c.ExpiresOn is not null)
            .Select(c => (c, c.ExpiresOn!.Value))];
        List<(ApiClientSummary Client, DateOnly Last)> lapsed = [.. on.Where(c => c.Last < today && c.Last >= today.AddDays(-LapsedWithinDays))];
        List<(ApiClientSummary Client, DateOnly Last)> expiring = [.. on.Where(c => c.Last >= today && c.Last <= today.AddDays(ReminderDays))];
        if (lapsed.Count > 0 || expiring.Count > 0)
        {
            await db.InTransactionAsync(async ct =>
            {
                foreach ((ApiClientSummary client, DateOnly last) in lapsed)
                {
                    await BookMailAsync(client, last, ApiKeyExpiryMail.Lapsed, ct).ConfigureAwait(false);
                }

                foreach ((ApiClientSummary client, DateOnly last) in expiring)
                {
                    await BookMailAsync(client, last, ApiKeyExpiryMail.Expiring, ct).ConfigureAwait(false);
                }

                foreach (Guid organiser in await identity.GetUsersWithPermissionAsync(ManagePermission, ct).ConfigureAwait(false))
                {
                    foreach ((ApiClientSummary client, DateOnly last) in lapsed)
                    {
                        await TellAsync(organiser, client, last, "lapsed", ct).ConfigureAwait(false);
                    }

                    foreach ((ApiClientSummary client, DateOnly last) in expiring)
                    {
                        await TellAsync(organiser, client, last, "expiring", ct).ConfigureAwait(false);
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

    // The contact's email, if the key has a contact: the host sends it unless the key's row says they were told.
    private Task BookMailAsync(ApiClientSummary client, DateOnly last, string notice, CancellationToken ct)
    {
        if (!client.HasContact)
        {
            return Task.CompletedTask;
        }

        ApiKeyExpiryMail mail = new(client.Id, last, notice);
        return db.EnqueueJobAsync(new JobRequest
        {
            JobType = ApiKeyExpiryMail.JobType,
            TenantId = tenant.TenantId,
            UniqueKey = mail.Key,
            Payload = mail,
            Priority = 50,
        }, ct);
    }

    // Once for each organiser, key, last day and notice: a retried sweep, or the next night's, says
    // nothing twice; a key given a new last day is told of again when that one nears.
    private Task TellAsync(Guid organiser, ApiClientSummary client, DateOnly last, string notice, CancellationToken ct) =>
        db.PublishAsync(tenant.TenantId, new NotificationRequested(
            organiser, Kind, "notify.apikey." + notice,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["name"] = client.Name,
                ["date"] = last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            },
            "/organiser/api-clients",
            $"apikey.{notice}:{client.Id:N}:{last.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:{organiser:N}"), ct);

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
/// Books each tenant's key sweep when the worker starts, to run at once: a key that ran out while
/// the worker was down is told of now, not tonight. One already waiting absorbs the booking.
/// </summary>
public sealed partial class ApiKeyExpirySweepScheduler(IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<ApiKeyExpirySweepScheduler> logger)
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
            JobType = ApiKeyExpirySweepHandler.JobType,
            TenantId = tenant,
            UniqueKey = ApiKeyExpirySweepHandler.KeyFor(tenant),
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

    [LoggerMessage(EventId = 4915, Level = LogLevel.Error, Message = "Booking the API key sweep failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

using System.Globalization;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Modules.Workforce.Training;

/// <summary>
/// Workforce's morning notices (D136), at half past six in the county's time. Each day, the adults
/// whose completion of a county course runs out within <see cref="WarningDays"/> days are warned
/// once, and those whose completion has just run out are told, in the inbox and by email. On
/// Mondays, each organisation's staff who approve hours hear how many hours have waited
/// <see cref="HoursWaitingDays"/> days or more. Then the next morning's sweep is booked.
/// </summary>
/// <remarks>
/// Each completion carries the last notice sent and for which expiry, so a retried sweep, or a
/// restart, says nothing twice; taking a course again gives it a new expiry, and new notices. A
/// completion that ran out more than <see cref="LapsedLookBackDays"/> days before a sweep first
/// saw it isn't announced: the county's older completions don't arrive as a flood the first
/// morning. Retired courses can't be taken again, so their completions aren't warned about.
/// </remarks>
public sealed class WorkforceNoticeSweepHandler(
    WorkforceDbContext db,
    TenantContext tenant,
    IClock clock,
    IDirectoryQueries directory,
    IIdentityQueries identity) : IJobHandler
{
    public static string JobType => "workforce.notice_sweep";

    /// <summary>Notification kinds (<c>ck_notification_kind</c>).</summary>
    public const string TrainingKind = "training_expiring";

    public const string HoursKind = "hours_waiting";

    /// <summary>The time, in the county's zone, the sweep runs each morning.</summary>
    public static readonly TimeOnly At = new(6, 30);

    public const int WarningDays = 30;

    public const int LapsedLookBackDays = 7;

    public const int HoursWaitingDays = 3;

    /// <summary>Who may approve hours (plan/04, D133): Identity holds the permission's name.</summary>
    public const string ApprovePermission = "hours.approve";

    /// <summary>One sweep per tenant waits at a time.</summary>
    public static string KeyFor(TenantId tenant) => $"{JobType}:{tenant.Value:N}";

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await SweepAsync(bookNext: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The day's notices, and on Mondays the hours digest; then the next morning booked.</summary>
    public async Task<(int Warned, int Lapsed, int Digests)> SweepAsync(bool bookNext, CancellationToken cancellationToken = default)
    {
        // Jobs run in UTC; the county's days are in its own zone.
        TimeZoneInfo zone = await ZoneAsync(cancellationToken).ConfigureAwait(false);
        tenant.SetTenant(tenant.TenantId, zone, tenant.Locale);
        DateOnly today = clock.TodayIn(zone);
        (int warned, int lapsed) = await TrainingAsync(today, cancellationToken).ConfigureAwait(false);
        int digests = today.DayOfWeek == DayOfWeek.Monday ? await HoursDigestAsync(today, cancellationToken).ConfigureAwait(false) : 0;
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

        return (warned, lapsed, digests);
    }

    /// <summary>
    /// Warns of completions running out within <see cref="WarningDays"/> days (not those completed
    /// within as many days, whose whole validity is short), and tells of those run out since
    /// yesterday or lately. Returns how many of each.
    /// </summary>
    public Task<(int Warned, int Lapsed)> TrainingAsync(DateOnly today, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            DateOnly horizon = today.AddDays(WarningDays);
            DateOnly lookBack = today.AddDays(-LapsedLookBackDays);
            var due = await (from e in db.CourseEnrollments
                             join c in db.Courses on e.CourseId equals c.Id
                             where c.Status == CourseStatuses.Published && e.CompletedAt != null && e.ExpiresOn != null
                                   && e.ExpiresOn <= horizon && e.ExpiresOn >= lookBack
                             select new { e, c.Title, c.Slug }).ToListAsync(ct).ConfigureAwait(false);
            int warned = 0;
            int lapsed = 0;
            foreach (var d in due)
            {
                DateOnly expires = d.e.ExpiresOn!.Value;
                string notice = expires < today ? TrainingNotice.Lapsed : TrainingNotice.Expiring;
                bool sent = d.e.ExpiryNoticeFor == expires && (d.e.ExpiryNotice == notice || d.e.ExpiryNotice == TrainingNotice.Lapsed);
                if (sent || (notice == TrainingNotice.Expiring && LocalDay(d.e.CompletedAt!.Value) > today.AddDays(-WarningDays)))
                {
                    continue;
                }

                d.e.ExpiryNoticeFor = expires;
                d.e.ExpiryNotice = notice;
                TrainingNotice email = new(d.e.UserId, d.e.CourseId, d.Title, d.Slug, expires, notice);
                await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                    d.e.UserId, TrainingKind, "notify.training." + notice,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["course"] = d.Title,
                        ["date"] = expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    },
                    "/training/" + d.Slug, email.UniqueKey), ct).ConfigureAwait(false);
                await db.EnqueueJobAsync(new JobRequest
                {
                    JobType = TrainingNotice.JobType,
                    TenantId = tenant.TenantId,
                    Payload = email,
                    UniqueKey = email.UniqueKey,
                }, ct).ConfigureAwait(false);
                if (notice == TrainingNotice.Lapsed)
                {
                    lapsed++;
                }
                else
                {
                    warned++;
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return (warned, lapsed);
        }, cancellationToken);

    /// <summary>
    /// For each organisation with hours that have waited <see cref="HoursWaitingDays"/> days or more:
    /// an inbox notice to each of its owners, admins and staff who may approve hours, with how many
    /// are waiting and since when. Once a day at most, whenever it's run. Returns how many were told.
    /// </summary>
    public Task<int> HoursDigestAsync(DateOnly today, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            DateTimeOffset before = clock.UtcNow.AddDays(-HoursWaitingDays);
            var waiting = await (from h in db.Hours.AsNoTracking()
                                 join a in db.GigAssignments.AsNoTracking() on h.AssignmentId equals a.Id
                                 where h.ApprovedAt == null && h.RejectedAt == null
                                 group h by a.OrgId into g
                                 select new { Org = g.Key, Count = g.Count(), Oldest = g.Min(h => h.SubmittedAt) })
                .ToListAsync(ct).ConfigureAwait(false);
            waiting = [.. waiting.Where(w => w.Oldest <= before)];
            if (waiting.Count == 0)
            {
                return 0;
            }

            HashSet<Guid> approvers = [.. await identity.GetUsersWithPermissionAsync(ApprovePermission, ct).ConfigureAwait(false)];
            string day = today.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            int told = 0;
            foreach (var w in waiting)
            {
                IReadOnlyList<OrganisationMembership> members = await directory.GetOrganisationMembersAsync(new OrganisationId(w.Org), ct).ConfigureAwait(false);
                Dictionary<string, string> words = new(StringComparer.Ordinal)
                {
                    ["count"] = w.Count.ToString(CultureInfo.InvariantCulture),
                    ["since"] = LocalDay(w.Oldest).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                };
                foreach (Guid person in members.Where(m => m.OrgRole is "owner" or "admin" or "staff" && approvers.Contains(m.UserId.Value))
                             .Select(m => m.UserId.Value).Distinct())
                {
                    await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                        person, HoursKind, "notify.hours.waiting", words, $"/provider/orgs/{w.Org:D}/hours",
                        $"hours_waiting:{w.Org:N}:{person:N}:{day}"), ct).ConfigureAwait(false);
                    told++;
                }
            }

            return told;
        }, cancellationToken);

    private DateOnly LocalDay(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, tenant.TimeZone).DateTime);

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
/// Books each tenant's notice sweep when the worker starts. A sweep already waiting absorbs the
/// booking, so a restart doesn't run it twice in a morning.
/// </summary>
public sealed partial class WorkforceNoticeScheduler(IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<WorkforceNoticeScheduler> logger) : BackgroundService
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

    /// <summary>Books the tenant's sweep for its next morning, unless one is already waiting.</summary>
    public static async Task<bool> BookAsync(IServiceProvider services, TenantId tenant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<TenantContext>().SetTenant(tenant, TimeZoneInfo.Utc, Locale.Default);
        WorkforceDbContext db = services.GetRequiredService<WorkforceDbContext>();
        IClock clock = services.GetRequiredService<IClock>();
        return await db.InTransactionAsync(async ct =>
        {
            Guid id = tenant.Value;
            string? name = await db.Database.SqlQuery<string>($"select timezone as \"Value\" from platform.tenant where id = {id}")
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            TimeZoneInfo zone = name is not null && TimeZoneInfo.TryFindSystemTimeZoneById(name, out TimeZoneInfo? found) ? found : TimeZoneInfo.Utc;
            return await db.EnqueueJobAsync(new JobRequest
            {
                JobType = WorkforceNoticeSweepHandler.JobType,
                TenantId = tenant,
                UniqueKey = WorkforceNoticeSweepHandler.KeyFor(tenant),
                RunAfter = WorkforceNoticeSweepHandler.NextRun(clock.UtcNow, zone),
            }, ct).ConfigureAwait(false);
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

    [LoggerMessage(EventId = 4602, Level = LogLevel.Error, Message = "Booking the workforce notice sweep failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

public static class WorkforceNoticeJobs
{
    /// <summary>The morning notice sweep and its booking at the worker's start (D136).</summary>
    public static IServiceCollection AddWorkforceNoticeJobs(this IServiceCollection services)
    {
        services.AddJobHandler<WorkforceNoticeSweepHandler>();
        services.AddHostedService<WorkforceNoticeScheduler>();
        return services;
    }
}

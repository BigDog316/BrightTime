using System.Globalization;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Integrations.Contracts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Integrations.Incidents;

/// <summary>
/// A reminder of an incident's deadline (D165): a day before it, and at it. While any district on
/// the open incident hasn't been told, everyone who keeps the register is told in the app, once
/// for each stage.
/// </summary>
public sealed class IncidentDeadlineHandler(IntegrationsDbContext db, TenantContext tenant, IIdentityQueries identity) : IJobHandler
{
    public static string JobType => "integration.incident_deadline";

    /// <summary>The notification kind (<c>ck_notification_kind</c>).</summary>
    public const string Kind = "security_incident";

    public const string Due = "due";
    public const string Late = "late";

    public sealed record Request(Guid IncidentId, string Stage);

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Request request = context.ReadPayload<Request>();
        Guid id = request.IncidentId;
        await db.InTransactionAsync(async ct =>
        {
            Pending? pending = await db.Database.SqlQuery<Pending>(
                    $"""
                     select i.title as "Title", i.discovered_at as "DiscoveredAt", i.notify_within_days::int as "Days",
                            (select count(*)::int from integration.security_incident_district d where d.incident_id = i.id and d.notified_at is null) as "Untold"
                       from integration.security_incident i
                      where i.id = {id} and i.state = 'open'
                     """)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (pending is not { Untold: > 0 })
            {
                return 0;
            }

            DateTimeOffset by = pending.DiscoveredAt.AddDays(pending.Days);
            foreach (Guid keeper in await identity.GetUsersWithPermissionAsync(SecurityIncidents.ManagePermission, ct).ConfigureAwait(false))
            {
                await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                    keeper, Kind, "notify.incident." + (request.Stage == Late ? Late : Due),
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["title"] = pending.Title,
                        ["count"] = pending.Untold.ToString(CultureInfo.InvariantCulture),
                        ["date"] = by.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    },
                    $"/organiser/incidents/{id:D}",
                    $"incident.{request.Stage}:{id:N}:{keeper:N}"), ct).ConfigureAwait(false);
            }

            return 0;
        }, cancellationToken).ConfigureAwait(false);
    }

    private sealed record Pending(string Title, DateTimeOffset DiscoveredAt, int Days, int Untold);
}

/// <summary>
/// Sends an approved families' notice (D165): finds who it's for, records each as told, puts it in
/// their app, and books an email to each adult. Run again after a failure, it tells nobody twice.
/// </summary>
/// <remarks>
/// For the families of a district's students: the households of the students the incident's
/// connections matched (D160), the owners and the students' own accounts. For organisations: every
/// household they hold anything of. For everyone: every live account. Only live accounts that
/// someone signs in to; child profiles are told through their guardians.
/// </remarks>
public sealed class IncidentFamiliesHandler(
    IntegrationsDbContext db, TenantContext tenant, IIdentityQueries identity, IEnrolmentQueries enrolments, IClock clock) : IJobHandler
{
    public static string JobType => "integration.incident_families";

    /// <summary>The notification kind (<c>ck_notification_kind</c>).</summary>
    public const string Kind = "security_notice";

    public sealed record Request(Guid NoticeId);

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Guid noticeId = context.ReadPayload<Request>().NoticeId;
        Notice? notice = await db.InTransactionAsync(ct => db.Database.SqlQuery<Notice>(
                $"""
                 select n.incident_id as "IncidentId", n.families_scope as "Scope", n.organisation_ids as "Organisations", i.title as "Title"
                   from integration.security_incident_notice n join integration.security_incident i on i.id = n.incident_id
                  where n.id = {noticeId} and n.audience = 'families' and n.approved_at is not null
                 """)
            .FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        if (notice is null)
        {
            return;
        }

        IReadOnlyList<Guid> people = await RecipientsAsync(notice, cancellationToken).ConfigureAwait(false);
        Guid tenantId = tenant.TenantId.Value;
        Guid[] ids = [.. people];
        DateTimeOffset now = clock.StoredNow();
        await db.InTransactionAsync(async ct =>
        {
            List<Guid> added = await db.Database.SqlQuery<Guid>(
                    $"""
                     insert into integration.security_incident_recipient (notice_id, user_id, tenant_id, notified_at)
                     select {noticeId}, u, {tenantId}, {now} from unnest({ids}) as u
                     on conflict (notice_id, user_id) do nothing
                     returning user_id as "Value"
                     """)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (Guid person in added)
            {
                await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                    person, Kind, "notify.incident.notice",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = notice.Title },
                    "/account/notices",
                    $"incident.notice:{noticeId:N}:{person:N}"), ct).ConfigureAwait(false);
                IncidentFamilyMail mail = new(noticeId, person);
                await db.EnqueueJobAsync(new JobRequest
                {
                    JobType = IncidentFamilyMail.JobType,
                    TenantId = tenant.TenantId,
                    UniqueKey = mail.Key,
                    Payload = mail,
                    Priority = 50,
                }, ct).ConfigureAwait(false);
            }

            await db.Database.ExecuteSqlAsync(
                $"""
                 update integration.security_incident_notice
                    set sent_at = coalesce(sent_at, {now}),
                        recipients = (select count(*)::int from integration.security_incident_recipient where notice_id = {noticeId})
                  where id = {noticeId}
                 """, ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<Guid>> RecipientsAsync(Notice notice, CancellationToken ct)
    {
        switch (notice.Scope)
        {
            case FamiliesScopes.Everyone:
                return await identity.GetLiveAccountIdsAsync(null, ct).ConfigureAwait(false);
            case FamiliesScopes.Organisations:
                return await identity.GetLiveAccountIdsAsync(
                    await enrolments.OrganisationHouseholdAccountsAsync(notice.Organisations, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            default:
                Guid incident = notice.IncidentId;
                List<Guid> students = await db.InTransactionAsync(c => db.Database.SqlQuery<Guid>(
                        $"""
                         select distinct m.internal_id as "Value"
                           from integration.external_identity_map m
                           join integration.security_incident_district d on d.connection_id = m.connection_id
                          where d.incident_id = {incident} and m.entity_kind = 'student'
                         """)
                    .ToListAsync(c), ct).ConfigureAwait(false);
                return await identity.GetLiveAccountIdsAsync(
                    await enrolments.HouseholdAccountsAsync(students, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
    }

    private sealed record Notice(Guid IncidentId, string Scope, Guid[] Organisations, string Title);
}

using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Contracts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Integrations.Incidents;

/// <summary>The kinds of data an incident may involve (<c>ck_incident_elements</c>), in the order they're shown.</summary>
public static class IncidentDataElements
{
    public static readonly string[] All =
        ["names", "contact", "date_of_birth", "school", "attendance", "health", "photos", "messages", "account", "payment", "other"];
}

/// <summary>Who a notice is for (<c>ck_incident_notice_audience</c>).</summary>
public static class IncidentAudiences
{
    public const string Districts = "districts";
    public const string Families = "families";

    public static readonly string[] All = [Districts, Families];
}

/// <summary>Which families a families' notice goes to (<c>ck_incident_notice_scope</c>).</summary>
public static class FamiliesScopes
{
    /// <summary>The households of the students the incident's districts' connections matched.</summary>
    public const string DistrictStudents = "district_students";

    /// <summary>Every household that chosen organisations hold anything of.</summary>
    public const string Organisations = "organisations";

    /// <summary>Every account in the county.</summary>
    public const string Everyone = "everyone";

    public static readonly string[] All = [DistrictStudents, Organisations, Everyone];
}

/// <summary>
/// How long the county has to tell a district of a breach involving its students' data, by its
/// student-privacy pack (D165). New York's Part 121 (§ 121.10) gives seven calendar days from
/// discovery; the other packs set no shorter period, so the county's own policy of 30 days stands
/// until its counsel sets another.
/// </summary>
public static class IncidentClock
{
    public const int NewYorkDays = 7;
    public const int DefaultDays = 30;

    public static int DaysFor(string? privacyPack) => privacyPack == "ny-ed-law-2d" ? NewYorkDays : DefaultDays;
}

/// <summary>What an organiser records about an incident.</summary>
public sealed record IncidentInput(
    string? Title,
    string? Summary,
    IReadOnlyList<string>? DataElements,
    DateTimeOffset? DiscoveredAt,
    DateTimeOffset? OccurredFrom = null,
    DateTimeOffset? OccurredTo = null);

/// <summary>A notice as drafted: for districts, or for families and which ones.</summary>
public sealed record IncidentNoticeInput(string? Audience, string? Body, string? FamiliesScope = null, IReadOnlyList<Guid>? OrganisationIds = null);

/// <summary>One line of the register.</summary>
public sealed record IncidentListItem(
    Guid Id,
    string Title,
    string State,
    DateTimeOffset DiscoveredAt,
    DateTimeOffset NotifyBy,
    int Districts,
    int DistrictsTold,
    bool Late,
    DateTimeOffset? ClosedAt);

/// <summary>A district on an incident: whom it's told through, and whether it has been.</summary>
public sealed record IncidentDistrictView(
    Guid ConnectionId,
    string ConnectionName,
    string ContactName,
    string ContactEmail,
    DateTimeOffset AddedAt,
    DateTimeOffset? NotifiedAt,
    string? NotifiedHow,
    Guid? NotifiedBy,
    string? NotifiedNote,
    bool Late);

/// <summary>A notice: drafted, then approved by someone else, then sent.</summary>
public sealed record IncidentNoticeView(
    Guid Id,
    string Audience,
    string? FamiliesScope,
    IReadOnlyList<Guid> OrganisationIds,
    string Body,
    Guid DraftedBy,
    DateTimeOffset DraftedAt,
    Guid? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset? SentAt,
    int? Recipients);

/// <summary>An incident as its organisers see it.</summary>
public sealed record IncidentView(
    Guid Id,
    string Title,
    string Summary,
    IReadOnlyList<string> DataElements,
    DateTimeOffset DiscoveredAt,
    DateTimeOffset? OccurredFrom,
    DateTimeOffset? OccurredTo,
    int NotifyWithinDays,
    DateTimeOffset NotifyBy,
    string State,
    Guid OpenedBy,
    DateTimeOffset CreatedAt,
    Guid UpdatedBy,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ClosedAt,
    Guid? ClosedBy,
    string? CloseNote,
    IReadOnlyList<IncidentDistrictView> Districts,
    IReadOnlyList<IncidentNoticeView> Notices)
{
    /// <summary>Any district not told by the deadline, or still not told past it.</summary>
    public bool Late => Districts.Any(d => d.Late);
}

/// <summary>A families' notice as a person who was sent it reads it.</summary>
public sealed record SecurityNoticeItem(Guid Id, string Title, string Body, DateTimeOffset SentAt);

/// <summary>
/// The register of security incidents (D165, <c>integration.security_incident</c>): a breach or
/// suspected breach, when it was discovered, what kinds of data it touched, and the districts
/// whose students' data is involved, each to be told within the county's
/// <see cref="IncidentClock"/> of discovery. Notices to districts and to families are written by
/// one person and approved by another (<c>ck_incident_notice_four_eyes</c>) before they go: a
/// districts' notice is emailed to each district's privacy contact; a families' notice is put in
/// the app of each person it's for, and emailed to the adults. An incident is closed only once
/// every district on it has been told. Every step is audited.
/// </summary>
public sealed class SecurityIncidents(IntegrationsDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock) : IIncidentNotices
{
    public const string Opened = "integration.incident.opened";
    public const string Changed = "integration.incident.changed";
    public const string DistrictAdded = "integration.incident.district_added";
    public const string DistrictRemoved = "integration.incident.district_removed";
    public const string DistrictTold = "integration.incident.district_told";
    public const string NoticeDrafted = "integration.incident.notice_drafted";
    public const string NoticeApproved = "integration.incident.notice_approved";
    public const string Closed = "integration.incident.closed";

    /// <summary>Who keeps the register (plan/04): Identity holds the permission's name.</summary>
    public const string ManagePermission = "incident.manage";

    public const int MinTitle = 5;
    public const int MaxTitle = 200;
    public const int MinSummary = 20;
    public const int MaxSummary = 4000;
    public const int MinBody = 20;
    public const int MaxBody = 6000;
    public const int MinNote = 5;
    public const int MaxNote = 1000;
    public const int MaxCloseNote = 2000;

    private const string IncidentColumns =
        """
        select id as "Id", title as "Title", summary as "Summary", data_elements as "DataElements", discovered_at as "DiscoveredAt",
               occurred_from as "OccurredFrom", occurred_to as "OccurredTo", notify_within_days::int as "NotifyWithinDays", state as "State",
               opened_by as "OpenedBy", created_at as "CreatedAt", updated_by as "UpdatedBy", updated_at as "UpdatedAt",
               closed_at as "ClosedAt", closed_by as "ClosedBy", close_note as "CloseNote"
          from integration.security_incident
        """;

    /// <summary>How many days the county has to tell a district, by its student-privacy pack.</summary>
    public async Task<int> ClockDaysAsync(CancellationToken cancellationToken = default) =>
        IncidentClock.DaysFor(await db.InTransactionAsync(ct => PackAsync(ct), cancellationToken).ConfigureAwait(false));

    /// <summary>The register: open ones first, most recently discovered first; or only those open.</summary>
    public Task<IReadOnlyList<IncidentListItem>> ListAsync(bool openOnly = false, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.UtcNow;
        return db.InTransactionAsync<IReadOnlyList<IncidentListItem>>(async ct =>
        {
            List<ListRow> rows = await db.Database.SqlQuery<ListRow>(
                    $"""
                     select i.id as "Id", i.title as "Title", i.state as "State", i.discovered_at as "DiscoveredAt",
                            i.notify_within_days::int as "Days", i.closed_at as "ClosedAt",
                            count(d.connection_id)::int as "Districts", count(d.notified_at)::int as "Told",
                            max(d.notified_at) as "LastTold"
                       from integration.security_incident i left join integration.security_incident_district d on d.incident_id = i.id
                      where not {openOnly} or i.state = 'open'
                      group by i.id
                      order by (i.state = 'open') desc, i.discovered_at desc, i.id
                     """)
                .ToListAsync(ct).ConfigureAwait(false);
            return [.. rows.Select(r =>
            {
                DateTimeOffset by = r.DiscoveredAt.AddDays(r.Days);
                bool late = (r.Told < r.Districts && now > by) || (r.LastTold is { } told && told > by);
                return new IncidentListItem(r.Id, r.Title, r.State, r.DiscoveredAt, by, r.Districts, r.Told, late, r.ClosedAt);
            })];
        }, cancellationToken);
    }

    public Task<IncidentView?> FindAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(ct => ViewAsync(id, ct), cancellationToken);

    /// <summary>
    /// Records an incident, open, with the districts whose students' data is involved (each needs
    /// its privacy contact), and books the reminders of the deadline.
    /// </summary>
    public async Task<Result<Guid>> OpenAsync(IncidentInput input, IReadOnlyList<Guid> connectionIds, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(connectionIds);
        Result<CheckedIncident> valid = Check(input);
        if (!valid.IsSuccess)
        {
            return Result<Guid>.Failure(valid.Error!);
        }

        CheckedIncident c = valid.Value;
        Guid id = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        return await db.InTransactionAsync(async ct =>
        {
            int days = IncidentClock.DaysFor(await PackAsync(ct).ConfigureAwait(false));
            Result<List<ContactRow>> contacts = await ContactsAsync(connectionIds, ct).ConfigureAwait(false);
            if (!contacts.IsSuccess)
            {
                return Result<Guid>.Failure(contacts.Error!);
            }

            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into integration.security_incident (id, tenant_id, title, summary, data_elements, discovered_at, occurred_from, occurred_to,
                                                            notify_within_days, state, opened_by, created_at, updated_at, updated_by)
                 values ({id}, {tenantId}, {c.Title}, {c.Summary}, {c.Elements}, {c.DiscoveredAt}, {c.OccurredFrom}, {c.OccurredTo},
                         {(short)days}, 'open', {by}, {now}, {now}, {by})
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Opened, id, actor, ct, ("days", days.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            await AddDistrictsCoreAsync(id, contacts.Value, actor, now, ct).ConfigureAwait(false);
            await BookRemindersAsync(id, c.DiscoveredAt, days, ct).ConfigureAwait(false);
            return Result<Guid>.Success(id);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes what's recorded about an open incident. The day it was discovered may only move
    /// earlier: moving it later would move the deadline.
    /// </summary>
    public async Task<Result> SaveAsync(Guid id, IncidentInput input, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        Result<CheckedIncident> valid = Check(input);
        if (!valid.IsSuccess)
        {
            return Result.Failure(valid.Error!);
        }

        CheckedIncident c = valid.Value;
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        return await db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is not { } row)
            {
                return Result.Failure(NotFound());
            }

            if (row.State != "open")
            {
                return Result.Failure(IsClosed());
            }

            if (c.DiscoveredAt > row.DiscoveredAt)
            {
                return Result.Failure(Error.Validation("incident.discovered_later",
                    "The day it was discovered can only move earlier: moving it later would move the deadline."));
            }

            await db.Database.ExecuteSqlAsync(
                $"""
                 update integration.security_incident
                    set title = {c.Title}, summary = {c.Summary}, data_elements = {c.Elements}, discovered_at = {c.DiscoveredAt},
                        occurred_from = {c.OccurredFrom}, occurred_to = {c.OccurredTo}, updated_at = {now}, updated_by = {by}
                  where id = {id}
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Changed, id, actor, ct).ConfigureAwait(false);
            if (c.DiscoveredAt < row.DiscoveredAt)
            {
                await BookRemindersAsync(id, c.DiscoveredAt, row.NotifyWithinDays, ct).ConfigureAwait(false);
            }

            return Result.Success();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds districts to an open incident; each needs its privacy contact, taken as it is now.</summary>
    public Task<Result> AddDistrictsAsync(Guid id, IReadOnlyList<Guid> connectionIds, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionIds);
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is not { } row)
            {
                return Result.Failure(NotFound());
            }

            if (row.State != "open")
            {
                return Result.Failure(IsClosed());
            }

            Result<List<ContactRow>> contacts = await ContactsAsync(connectionIds, ct).ConfigureAwait(false);
            if (!contacts.IsSuccess)
            {
                return Result.Failure(contacts.Error!);
            }

            await AddDistrictsCoreAsync(id, contacts.Value, actor, now, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>Takes a district off an open incident: only one not yet told, added by mistake.</summary>
    public Task<Result> RemoveDistrictAsync(Guid id, Guid connectionId, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is not { } row)
            {
                return Result.Failure(NotFound());
            }

            if (row.State != "open")
            {
                return Result.Failure(IsClosed());
            }

            int removed = await db.Database.ExecuteSqlAsync(
                $"delete from integration.security_incident_district where incident_id = {id} and connection_id = {connectionId} and notified_at is null",
                ct).ConfigureAwait(false);
            if (removed == 0)
            {
                return Result.Failure(Error.Conflict("incident.district_told", "That district isn't on the incident, or has already been told."));
            }

            await AuditAsync(DistrictRemoved, id, actor, ct, ("connection", connectionId.ToString("D"))).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>
    /// Records that a district was told some other way (a call, a letter), with how: what's
    /// needed when an email isn't enough or didn't go.
    /// </summary>
    public Task<Result> MarkToldByHandAsync(Guid id, Guid connectionId, string? note, UserId actor, CancellationToken cancellationToken = default)
    {
        string? how = note?.Trim();
        if (how is null || how.Length is < MinNote or > MaxNote)
        {
            return Task.FromResult(Result.Failure(Error.Validation("incident.told_note", "Say how and when the district was told: 5 to 1000 characters.")));
        }

        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is null)
            {
                return Result.Failure(NotFound());
            }

            int told = await db.Database.ExecuteSqlAsync(
                $"""
                 update integration.security_incident_district
                    set notified_at = {now}, notified_how = 'by_hand', notified_by = {by}, notified_note = {how}
                  where incident_id = {id} and connection_id = {connectionId} and notified_at is null
                 """, ct).ConfigureAwait(false);
            if (told == 0)
            {
                return Result.Failure(Error.Conflict("incident.district_told", "That district isn't on the incident, or has already been told."));
            }

            await AuditAsync(DistrictTold, id, actor, ct, ("connection", connectionId.ToString("D")), ("how", "by_hand")).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>Drafts a notice, replacing the draft for that audience that's waiting, if any.</summary>
    public async Task<Result<Guid>> DraftNoticeAsync(Guid id, IncidentNoticeInput input, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Audience is not { } audience || !IncidentAudiences.All.Contains(audience, StringComparer.Ordinal))
        {
            return Result<Guid>.Failure(Error.Validation("incident.audience", "Choose who the notice is for: the districts, or families."));
        }

        string? body = input.Body?.Trim();
        if (body is null || body.Length is < MinBody or > MaxBody)
        {
            return Result<Guid>.Failure(Error.Validation("incident.body", $"Write the notice: {MinBody} to {MaxBody} characters.",
                arguments: new Dictionary<string, object>(StringComparer.Ordinal) { ["min"] = MinBody, ["max"] = MaxBody }));
        }

        string? scope = null;
        Guid[] orgs = [];
        if (audience == IncidentAudiences.Families)
        {
            if (input.FamiliesScope is not { } s || !FamiliesScopes.All.Contains(s, StringComparer.Ordinal))
            {
                return Result<Guid>.Failure(Error.Validation("incident.scope", "Choose which families are told."));
            }

            scope = s;
            orgs = scope == FamiliesScopes.Organisations ? [.. (input.OrganisationIds ?? []).Distinct()] : [];
            if (scope == FamiliesScopes.Organisations && orgs.Length == 0)
            {
                return Result<Guid>.Failure(Error.Validation("incident.organisations", "Choose the organisations whose families are told."));
            }
        }

        Guid noticeId = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        return await db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is not { } row)
            {
                return Result<Guid>.Failure(NotFound());
            }

            if (row.State != "open")
            {
                return Result<Guid>.Failure(IsClosed());
            }

            if (audience == IncidentAudiences.Districts || scope == FamiliesScopes.DistrictStudents)
            {
                bool any = await db.Database.SqlQuery<int>($"select 1 as \"Value\" from integration.security_incident_district where incident_id = {id}")
                    .AnyAsync(ct).ConfigureAwait(false);
                if (!any)
                {
                    return Result<Guid>.Failure(NoDistricts());
                }
            }

            await db.Database.ExecuteSqlAsync(
                $"delete from integration.security_incident_notice where incident_id = {id} and audience = {audience} and approved_at is null", ct)
                .ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into integration.security_incident_notice (id, tenant_id, incident_id, audience, families_scope, organisation_ids, body, drafted_by, drafted_at)
                 values ({noticeId}, {tenantId}, {id}, {audience}, {scope}, {orgs}, {body}, {by}, {now})
                 """, ct).ConfigureAwait(false);
            await AuditAsync(NoticeDrafted, id, actor, ct, ("notice", noticeId.ToString("D")), ("audience", audience)).ConfigureAwait(false);
            return Result<Guid>.Success(noticeId);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Approves a drafted notice and sends it: never by whoever drafted it. A districts' notice
    /// is emailed to each district on the incident not yet told; a families' notice is put in the
    /// app of each person it's for and emailed to the adults, by the worker.
    /// </summary>
    public Task<Result> ApproveNoticeAsync(Guid noticeId, UserId actor, CancellationToken cancellationToken = default)
    {
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            NoticeRow? notice = await db.Database.SqlQuery<NoticeRow>(
                    $"""
                     select n.id as "Id", n.incident_id as "IncidentId", n.audience as "Audience", n.drafted_by as "DraftedBy",
                            n.approved_at as "ApprovedAt", i.state as "State"
                       from integration.security_incident_notice n join integration.security_incident i on i.id = n.incident_id
                      where n.id = {noticeId}
                      for update of n, i
                     """)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (notice is null)
            {
                return Result.Failure(Error.NotFound("incident.notice_not_found", "There's no such notice."));
            }

            if (notice.ApprovedAt is not null)
            {
                return Result.Failure(Error.Conflict("incident.notice_approved", "That notice has already been approved and sent."));
            }

            if (notice.State != "open")
            {
                return Result.Failure(IsClosed());
            }

            if (notice.DraftedBy == by)
            {
                return Result.Failure(Error.Forbidden("incident.own_draft", "You wrote this notice, so someone else has to approve it."));
            }

            Guid incidentId = notice.IncidentId;
            if (notice.Audience == IncidentAudiences.Districts)
            {
                List<Guid> untold = await db.Database.SqlQuery<Guid>(
                        $"select connection_id as \"Value\" from integration.security_incident_district where incident_id = {incidentId} and notified_at is null order by 1")
                    .ToListAsync(ct).ConfigureAwait(false);
                if (untold.Count == 0)
                {
                    return Result.Failure(Error.Conflict("incident.all_told", "Every district on the incident has already been told."));
                }

                int count = untold.Count;
                await db.Database.ExecuteSqlAsync(
                    $"update integration.security_incident_notice set approved_by = {by}, approved_at = {now}, sent_at = {now}, recipients = {count} where id = {noticeId}",
                    ct).ConfigureAwait(false);
                foreach (Guid connection in untold)
                {
                    IncidentDistrictMail mail = new(noticeId, connection);
                    await db.EnqueueJobAsync(new JobRequest
                    {
                        JobType = IncidentDistrictMail.JobType,
                        TenantId = tenant.TenantId,
                        UniqueKey = mail.Key,
                        Payload = mail,
                        Priority = 10,
                    }, ct).ConfigureAwait(false);
                }
            }
            else
            {
                await db.Database.ExecuteSqlAsync(
                    $"update integration.security_incident_notice set approved_by = {by}, approved_at = {now} where id = {noticeId}", ct).ConfigureAwait(false);
                await db.EnqueueJobAsync(new JobRequest
                {
                    JobType = IncidentFamiliesHandler.JobType,
                    TenantId = tenant.TenantId,
                    UniqueKey = $"{IncidentFamiliesHandler.JobType}:{noticeId:N}",
                    Payload = new IncidentFamiliesHandler.Request(noticeId),
                    Priority = 20,
                }, ct).ConfigureAwait(false);
            }

            await AuditAsync(NoticeApproved, incidentId, actor, ct, ("notice", noticeId.ToString("D")), ("audience", notice.Audience)).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>Closes an incident, with what came of it: only once every district on it has been told.</summary>
    public Task<Result> CloseAsync(Guid id, string? note, UserId actor, CancellationToken cancellationToken = default)
    {
        string? outcome = note?.Trim();
        if (outcome is null || outcome.Length is < MinNote or > MaxCloseNote)
        {
            return Task.FromResult(Result.Failure(Error.Validation("incident.close_note", "Say what came of it: 5 to 2000 characters.")));
        }

        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is not { } row)
            {
                return Result.Failure(NotFound());
            }

            if (row.State != "open")
            {
                return Result.Failure(IsClosed());
            }

            bool untold = await db.Database.SqlQuery<int>(
                    $"select 1 as \"Value\" from integration.security_incident_district where incident_id = {id} and notified_at is null")
                .AnyAsync(ct).ConfigureAwait(false);
            if (untold)
            {
                return Result.Failure(Error.Conflict("incident.districts_untold", "Tell every district on the incident before closing it."));
            }

            await db.Database.ExecuteSqlAsync(
                $"""
                 update integration.security_incident
                    set state = 'closed', closed_at = {now}, closed_by = {by}, close_note = {outcome}, updated_at = {now}, updated_by = {by}
                  where id = {id}
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Closed, id, actor, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>The families' notices a person was sent, newest first (D165).</summary>
    public Task<IReadOnlyList<SecurityNoticeItem>> NoticesForAsync(UserId person, CancellationToken cancellationToken = default)
    {
        Guid p = person.Value;
        return db.InTransactionAsync<IReadOnlyList<SecurityNoticeItem>>(async ct =>
            await db.Database.SqlQuery<SecurityNoticeItem>(
                    $"""
                     select n.id as "Id", i.title as "Title", n.body as "Body", r.notified_at as "SentAt"
                       from integration.security_incident_recipient r
                       join integration.security_incident_notice n on n.id = r.notice_id
                       join integration.security_incident i on i.id = n.incident_id
                      where r.user_id = {p}
                      order by r.notified_at desc, n.id
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);
    }

    public async Task<IncidentDistrictLetter?> DistrictLetterAsync(Guid noticeId, Guid connectionId, CancellationToken cancellationToken = default) =>
        await db.InTransactionAsync(ct => db.Database.SqlQuery<LetterRow>(
                $"""
                 select d.contact_email as "To", d.contact_name as "ContactName", c.display_name as "ConnectionName", i.title as "Title",
                        i.discovered_at as "DiscoveredAt", i.occurred_from as "OccurredFrom", i.occurred_to as "OccurredTo",
                        i.data_elements as "DataElements", n.body as "Body"
                   from integration.security_incident_notice n
                   join integration.security_incident i on i.id = n.incident_id
                   join integration.security_incident_district d on d.incident_id = i.id and d.connection_id = {connectionId}
                   join integration.district_connection c on c.id = d.connection_id
                  where n.id = {noticeId} and n.audience = 'districts' and n.approved_at is not null and d.notified_at is null
                 """)
            .FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false) is { } r
            ? new IncidentDistrictLetter(r.To, r.ContactName, r.ConnectionName, r.Title, r.DiscoveredAt, r.OccurredFrom, r.OccurredTo, r.DataElements, r.Body)
            : null;

    public Task MarkDistrictEmailedAsync(Guid noticeId, Guid connectionId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            // Not composed (no FirstOrDefault): an update can't be wrapped in a select.
            List<Guid> incident = await db.Database.SqlQuery<Guid>(
                    $"""
                     update integration.security_incident_district d set notified_at = {now}, notified_how = 'email'
                       from integration.security_incident_notice n
                      where n.id = {noticeId} and d.incident_id = n.incident_id and d.connection_id = {connectionId} and d.notified_at is null
                      returning d.incident_id as "Value"
                     """)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (Guid id in incident)
            {
                await AuditAsync(DistrictTold, id, null, ct, ("connection", connectionId.ToString("D")), ("how", "email"), ("notice", noticeId.ToString("D")))
                    .ConfigureAwait(false);
            }

            return 0;
        }, cancellationToken);
    }

    public Task<IncidentFamilyLetter?> FamilyLetterAsync(Guid noticeId, Guid userId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(ct => db.Database.SqlQuery<IncidentFamilyLetter>(
                $"""
                 select i.title as "Title", n.body as "Body"
                   from integration.security_incident_recipient r
                   join integration.security_incident_notice n on n.id = r.notice_id
                   join integration.security_incident i on i.id = n.incident_id
                  where r.notice_id = {noticeId} and r.user_id = {userId} and r.emailed_at is null
                 """)
            .FirstOrDefaultAsync(ct), cancellationToken);

    public Task MarkFamilyEmailedAsync(Guid noticeId, Guid userId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(ct => db.Database.ExecuteSqlAsync(
            $"update integration.security_incident_recipient set emailed_at = {now} where notice_id = {noticeId} and user_id = {userId} and emailed_at is null",
            ct), cancellationToken);
    }

    // ---------------------------------------------------------------------------------------

    // Each district's privacy contact as it is now, or why one can't be added.
    private async Task<Result<List<ContactRow>>> ContactsAsync(IReadOnlyList<Guid> connectionIds, CancellationToken ct)
    {
        Guid[] ids = [.. connectionIds.Distinct()];
        List<ContactRow> found = await db.Database.SqlQuery<ContactRow>(
                $"""
                 select id as "Id", privacy_contact_name as "Name", privacy_contact_email as "Email"
                   from integration.district_connection where id = any({ids}) order by id
                 """)
            .ToListAsync(ct).ConfigureAwait(false);
        if (found.Count != ids.Length)
        {
            return Result<List<ContactRow>>.Failure(Error.NotFound("district.not_found", "There's no such district connection."));
        }

        if (found.Any(c => c.Name is null || c.Email is null))
        {
            return Result<List<ContactRow>>.Failure(Error.Validation("incident.no_contact",
                "Each district needs its privacy contact before it can be added: give one on its connection first."));
        }

        return Result<List<ContactRow>>.Success(found);
    }

    private async Task AddDistrictsCoreAsync(Guid id, List<ContactRow> contacts, UserId actor, DateTimeOffset now, CancellationToken ct)
    {
        Guid tenantId = tenant.TenantId.Value;
        foreach ((Guid connection, string? name, string? email) in contacts)
        {
            int added = await db.Database.ExecuteSqlAsync(
                $"""
                 insert into integration.security_incident_district (incident_id, connection_id, tenant_id, contact_name, contact_email, added_at)
                 values ({id}, {connection}, {tenantId}, {name}, {email}, {now})
                 on conflict (incident_id, connection_id) do nothing
                 """, ct).ConfigureAwait(false);
            if (added > 0)
            {
                await AuditAsync(DistrictAdded, id, actor, ct, ("connection", connection.ToString("D"))).ConfigureAwait(false);
            }
        }
    }

    // A reminder a day before the deadline and another at it, to whoever keeps the register, while
    // any district isn't told. Keyed by when they're due, so an earlier discovery books new ones.
    private async Task BookRemindersAsync(Guid id, DateTimeOffset discoveredAt, int days, CancellationToken ct)
    {
        DateTimeOffset by = discoveredAt.AddDays(days);
        foreach ((string stage, DateTimeOffset at) in new[] { (IncidentDeadlineHandler.Due, by.AddDays(-1)), (IncidentDeadlineHandler.Late, by) })
        {
            await db.EnqueueJobAsync(new JobRequest
            {
                JobType = IncidentDeadlineHandler.JobType,
                TenantId = tenant.TenantId,
                UniqueKey = $"{IncidentDeadlineHandler.JobType}:{id:N}:{stage}:{at.UtcTicks}",
                Payload = new IncidentDeadlineHandler.Request(id, stage),
                RunAfter = at,
            }, ct).ConfigureAwait(false);
        }
    }

    private async Task<IncidentView?> ViewAsync(Guid id, CancellationToken ct)
    {
        if (await RowAsync(id, ct).ConfigureAwait(false) is not { } row)
        {
            return null;
        }

        DateTimeOffset by = row.DiscoveredAt.AddDays(row.NotifyWithinDays);
        DateTimeOffset now = clock.UtcNow;
        List<DistrictRow> districts = await db.Database.SqlQuery<DistrictRow>(
                $"""
                 select d.connection_id as "ConnectionId", c.display_name as "ConnectionName", d.contact_name as "ContactName",
                        d.contact_email as "ContactEmail", d.added_at as "AddedAt", d.notified_at as "NotifiedAt", d.notified_how as "NotifiedHow",
                        d.notified_by as "NotifiedBy", d.notified_note as "NotifiedNote"
                   from integration.security_incident_district d join integration.district_connection c on c.id = d.connection_id
                  where d.incident_id = {id}
                  order by c.display_name, d.connection_id
                 """)
            .ToListAsync(ct).ConfigureAwait(false);
        List<NoticeFull> notices = await db.Database.SqlQuery<NoticeFull>(
                $"""
                 select id as "Id", audience as "Audience", families_scope as "FamiliesScope", organisation_ids as "OrganisationIds", body as "Body",
                        drafted_by as "DraftedBy", drafted_at as "DraftedAt", approved_by as "ApprovedBy", approved_at as "ApprovedAt",
                        sent_at as "SentAt", recipients as "Recipients"
                   from integration.security_incident_notice where incident_id = {id}
                  order by drafted_at, id
                 """)
            .ToListAsync(ct).ConfigureAwait(false);
        return new IncidentView(
            row.Id, row.Title, row.Summary, row.DataElements, row.DiscoveredAt, row.OccurredFrom, row.OccurredTo, row.NotifyWithinDays, by,
            row.State, row.OpenedBy, row.CreatedAt, row.UpdatedBy, row.UpdatedAt, row.ClosedAt, row.ClosedBy, row.CloseNote,
            [.. districts.Select(d => new IncidentDistrictView(d.ConnectionId, d.ConnectionName, d.ContactName, d.ContactEmail, d.AddedAt, d.NotifiedAt,
                d.NotifiedHow, d.NotifiedBy, d.NotifiedNote, (d.NotifiedAt ?? now) > by))],
            [.. notices.Select(n => new IncidentNoticeView(n.Id, n.Audience, n.FamiliesScope, n.OrganisationIds, n.Body, n.DraftedBy, n.DraftedAt,
                n.ApprovedBy, n.ApprovedAt, n.SentAt, n.Recipients))]);
    }

    private Task<string?> PackAsync(CancellationToken ct)
    {
        Guid tenantId = tenant.TenantId.Value;
        return db.Database.SqlQuery<string>($"select student_privacy_pack as \"Value\" from platform.tenant where id = {tenantId}").FirstOrDefaultAsync(ct);
    }

    private Task<IncidentRow?> RowAsync(Guid id, CancellationToken ct, bool forUpdate = false) =>
        db.Database.SqlQueryRaw<IncidentRow>(forUpdate ? IncidentColumns + " where id = {0} for update" : IncidentColumns + " where id = {0}", id)
            .FirstOrDefaultAsync(ct);

    private Result<CheckedIncident> Check(IncidentInput input)
    {
        static Result<CheckedIncident> No(string code, string message) => Result<CheckedIncident>.Failure(Error.Validation(code, message));

        if (input.Title?.Trim() is not { Length: >= MinTitle and <= MaxTitle } title)
        {
            return No("incident.title", "Give the incident a title: 5 to 200 characters.");
        }

        if (input.Summary?.Trim() is not { Length: >= MinSummary and <= MaxSummary } summary)
        {
            return No("incident.summary", "Say what happened, as far as it's known: 20 to 4000 characters.");
        }

        string[] given = [.. (input.DataElements ?? []).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim())];
        if (given.Any(e => !IncidentDataElements.All.Contains(e, StringComparer.Ordinal)))
        {
            return No("incident.elements", "Choose the kinds of data from the list.");
        }

        DateTimeOffset now = clock.UtcNow;
        if (input.DiscoveredAt is not { } discovered || discovered > now.AddMinutes(5))
        {
            return No("incident.discovered", "Say when it was discovered: no later than now.");
        }

        if (input.OccurredFrom is { } from && input.OccurredTo is { } to && to < from)
        {
            return No("incident.window", "It can't have begun or ended in the future, or ended before it began.");
        }

        if (input.OccurredFrom > now.AddMinutes(5) || input.OccurredTo > now.AddMinutes(5))
        {
            return No("incident.window", "It can't have begun or ended in the future, or ended before it began.");
        }

        string[] elements = [.. IncidentDataElements.All.Where(e => given.Contains(e, StringComparer.Ordinal))];
        return Result<CheckedIncident>.Success(new CheckedIncident(title, summary, elements,
            discovered.ToUniversalTime(), input.OccurredFrom?.ToUniversalTime(), input.OccurredTo?.ToUniversalTime()));
    }

    private static Error NotFound() => Error.NotFound("incident.not_found", "There's no such incident.");

    private static Error IsClosed() => Error.Conflict("incident.closed", "That incident is closed.");

    private static Error NoDistricts() =>
        Error.Validation("incident.no_districts", "Add the districts whose students' data is involved first.");

    private Task AuditAsync(string action, Guid id, UserId? actor, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            ActorId = actor,
            SubjectKind = "security_incident",
            SubjectIds = [id],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private sealed record CheckedIncident(
        string Title, string Summary, string[] Elements, DateTimeOffset DiscoveredAt, DateTimeOffset? OccurredFrom, DateTimeOffset? OccurredTo);

    private sealed record ListRow(Guid Id, string Title, string State, DateTimeOffset DiscoveredAt, int Days, DateTimeOffset? ClosedAt,
        int Districts, int Told, DateTimeOffset? LastTold);

    private sealed record IncidentRow(
        Guid Id, string Title, string Summary, string[] DataElements, DateTimeOffset DiscoveredAt, DateTimeOffset? OccurredFrom, DateTimeOffset? OccurredTo,
        int NotifyWithinDays, string State, Guid OpenedBy, DateTimeOffset CreatedAt, Guid UpdatedBy, DateTimeOffset UpdatedAt,
        DateTimeOffset? ClosedAt, Guid? ClosedBy, string? CloseNote);

    private sealed record DistrictRow(
        Guid ConnectionId, string ConnectionName, string ContactName, string ContactEmail, DateTimeOffset AddedAt, DateTimeOffset? NotifiedAt,
        string? NotifiedHow, Guid? NotifiedBy, string? NotifiedNote);

    private sealed record NoticeRow(Guid Id, Guid IncidentId, string Audience, Guid DraftedBy, DateTimeOffset? ApprovedAt, string State);

    private sealed record NoticeFull(
        Guid Id, string Audience, string? FamiliesScope, Guid[] OrganisationIds, string Body, Guid DraftedBy, DateTimeOffset DraftedAt,
        Guid? ApprovedBy, DateTimeOffset? ApprovedAt, DateTimeOffset? SentAt, int? Recipients);

    private sealed record ContactRow(Guid Id, string? Name, string? Email);

    private sealed record LetterRow(
        string To, string ContactName, string ConnectionName, string Title, DateTimeOffset DiscoveredAt, DateTimeOffset? OccurredFrom,
        DateTimeOffset? OccurredTo, string[] DataElements, string Body);
}

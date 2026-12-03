using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Domain;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Modules.Identity.Rights;

/// <summary>
/// A request as the person who made it sees it (D163). <see cref="ForChild"/> when a guardian
/// asked about a child profile, named by <see cref="SubjectName"/>. <see cref="AvailableUntil"/>
/// is set while a copy can still be downloaded.
/// </summary>
public sealed record SubjectRequestView(
    Guid Id, string Kind, string State, bool ForChild, string? SubjectName, string? Details, string? Note,
    DateTimeOffset CreatedAt, DateTimeOffset DueAt, DateTimeOffset? ClosedAt, DateTimeOffset? AvailableUntil);

/// <summary>
/// A request on the county's list (D163). <see cref="Requester"/> is the asker's email (an adult)
/// or user name (a young person); <see cref="SubjectName"/> is a child profile's name when a
/// guardian asked about one, else null. <see cref="HandledByMe"/> when the reader took it on.
/// </summary>
public sealed record SubjectRequestQueueItem(
    Guid Id, string Kind, string State, string Requester, string? SubjectName, string? Details, string? Note,
    DateTimeOffset CreatedAt, DateTimeOffset DueAt, DateTimeOffset? ClosedAt, bool Overdue, bool Taken, bool HandledByMe, bool Own);

/// <summary>A copy of a person's data, for whoever asked for it.</summary>
public sealed record SubjectCopyFile(byte[] Bytes, string FileName);

/// <summary>
/// Requests about a person's own data (D163): a copy of everything kept about them, made at once
/// and kept for whoever asked for <see cref="AvailableDays"/> days; or a correction, which the
/// county's organisers (<c>subject_request.fulfil</c>) take on and answer within
/// <see cref="DueDays"/> days. A verified guardian who may see what a child profile does asks
/// for that child's. Every step is audited, each download too. Deletion is the next slice (Q5).
/// </summary>
/// <remarks>
/// The copy itself is made by the host, which can reach every module (<c>SubjectCopies</c> in the
/// API); this keeps the request, its file, and who may have it. Asking needs a recent sign-in,
/// so the request is verified as it's made.
/// </remarks>
public sealed class SubjectRequests(IdentityDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock, IIdentityQueries identity)
{
    public const string Copied = "identity.subject_request.copied";
    public const string Asked = "identity.subject_request.asked";
    public const string Downloaded = "identity.subject_request.downloaded";
    public const string Withdrawn = "identity.subject_request.withdrawn";
    public const string Taken = "identity.subject_request.taken";
    public const string Completed = "identity.subject_request.completed";
    public const string Rejected = "identity.subject_request.rejected";
    public const string Expired = "identity.subject_request.expired";

    /// <summary>The notification kind (<c>ck_notification_kind</c>).</summary>
    public const string NotificationKind = "subject_request";

    public const string Export = "export";
    public const string Correct = "correct";

    public const int DueDays = 30;
    public const int AvailableDays = 7;
    public const int CopyGapHours = 24;
    public const int MinDetails = 10;
    public const int MaxDetails = 2000;
    public const int MaxNote = 1000;

    /// <summary>
    /// Whose data a request is about: the asker's own, or a child profile's for a verified
    /// guardian whose link lets them see what the child does (as D96's record log).
    /// </summary>
    public async Task<Result<UserId>> SubjectForAsync(UserId requester, Guid? childId, CancellationToken cancellationToken = default)
    {
        if (childId is not { } id || id == requester.Value)
        {
            return Result<UserId>.Success(requester);
        }

        GuardianRelationship? link = (await identity.GetChildrenAsync(requester, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(c => c.ChildUserId.Value == id);
        if (link is null)
        {
            return Result<UserId>.Failure(Error.NotFound("subject_request.child_not_found", "You aren't the verified guardian of a child profile like that."));
        }

        if (!link.CanViewActivity)
        {
            return Result<UserId>.Failure(Error.Forbidden("subject_request.guardian_view", "Your link to this child doesn't include seeing what they take part in."));
        }

        return link.IsChildProfile
            ? Result<UserId>.Success(link.ChildUserId)
            : Result<UserId>.Failure(Error.Forbidden("subject_request.child_claimed", "Their data is theirs to ask for now that they have their own account."));
    }

    /// <summary>Whether a copy may be made now: one a day for each asker and person.</summary>
    public async Task<Result> CanCopyAsync(UserId subject, UserId requester, CancellationToken cancellationToken = default)
    {
        DateTimeOffset since = clock.StoredNow().AddHours(-CopyGapHours);
        Guid s = subject.Value;
        Guid r = requester.Value;
        bool recent = await db.InTransactionAsync(ct => db.Database.SqlQuery<bool>(
                $"""
                 select exists (select 1 from identity.subject_request
                                 where subject_user_id = {s} and requested_by_user_id = {r} and kind = 'export' and created_at > {since}) as "Value"
                 """).SingleAsync(ct), cancellationToken).ConfigureAwait(false);
        return recent
            ? Result.Failure(Error.Conflict("subject_request.too_soon", $"A copy was made in the last {CopyGapHours} hours. It's on the list to download.",
                new Dictionary<string, object>(StringComparer.Ordinal) { ["hours"] = CopyGapHours }))
            : Result.Success();
    }

    /// <summary>Keeps a copy just made, for its asker, and books its removal.</summary>
    public async Task<SubjectRequestView> RecordCopyAsync(UserId subject, UserId requester, byte[] copy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        Guid id = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        Guid s = subject.Value;
        Guid r = requester.Value;
        DateTimeOffset now = clock.StoredNow();
        DateTimeOffset due = now.AddDays(DueDays);
        DateTimeOffset expires = now.AddDays(AvailableDays);
        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into identity.subject_request
                   (id, tenant_id, subject_user_id, requested_by_user_id, kind, state, verified_at, due_at, closed_at, artifact, artifact_expires_at, created_at)
                 values ({id}, {tenantId}, {s}, {r}, 'export', 'completed', {now}, {due}, {now}, {copy}, {expires}, {now})
                 """, ct).ConfigureAwait(false);
            CopyExpires expiry = new(id);
            await db.EnqueueJobAsync(new JobRequest
            {
                JobType = CopyExpires.JobType,
                TenantId = tenant.TenantId,
                Payload = expiry,
                UniqueKey = expiry.UniqueKey,
                RunAfter = expires,
            }, ct).ConfigureAwait(false);
            await AuditAsync(Copied, id, subject, ct, ("bytes", copy.Length.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return (await MineAsync(requester, cancellationToken).ConfigureAwait(false)).Single(v => v.Id == id);
    }

    /// <summary>Asks the county to correct something, saying what's wrong; its organisers are told.</summary>
    public async Task<Result<SubjectRequestView>> AskCorrectionAsync(UserId subject, UserId requester, string? details, CancellationToken cancellationToken = default)
    {
        string text = details?.Trim() ?? "";
        if (text.Length is < MinDetails or > MaxDetails)
        {
            return Result<SubjectRequestView>.Failure(Error.Validation("subject_request.details",
                $"Say what's wrong and what it should be: {MinDetails} to {MaxDetails} characters."));
        }

        Guid id = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        Guid s = subject.Value;
        Guid r = requester.Value;
        DateTimeOffset now = clock.StoredNow();
        DateTimeOffset due = now.AddDays(DueDays);
        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into identity.subject_request (id, tenant_id, subject_user_id, requested_by_user_id, kind, state, details, verified_at, due_at, created_at)
                 values ({id}, {tenantId}, {s}, {r}, 'correct', 'received', {text}, {now}, {due}, {now})
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Asked, id, subject, ct, ("kind", Correct)).ConfigureAwait(false);
            IReadOnlyList<Guid> organisers = await identity.GetUsersWithPermissionAsync(Permissions.SubjectRequests.Fulfil, ct).ConfigureAwait(false);
            foreach (Guid organiser in organisers.Where(o => o != r))
            {
                await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                    organiser, NotificationKind, "notify.subject_request.received",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["date"] = due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                    "/organiser/subject-requests", $"subject_request.received:{id:N}:{organiser:N}"), ct).ConfigureAwait(false);
            }

            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return Result<SubjectRequestView>.Success((await MineAsync(requester, cancellationToken).ConfigureAwait(false)).Single(v => v.Id == id));
    }

    /// <summary>The requests someone made, about themselves or their children, newest first.</summary>
    public async Task<IReadOnlyList<SubjectRequestView>> MineAsync(UserId requester, CancellationToken cancellationToken = default)
    {
        Guid r = requester.Value;
        List<StoredRequest> found = await db.InTransactionAsync(ct => db.Database.SqlQueryRaw<StoredRequest>(
            Select + " where q.requested_by_user_id = {0} order by q.created_at desc limit 100", r).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = clock.UtcNow;
        return [.. found.Select(q => new SubjectRequestView(
            q.Id, q.Kind, q.State, q.SubjectId != q.RequesterId, q.SubjectId != q.RequesterId ? q.SubjectName : null, q.Details, q.Note,
            q.CreatedAt, q.DueAt, q.ClosedAt, q.HasCopy && q.ExpiresAt > now ? q.ExpiresAt : null))];
    }

    /// <summary>Withdraws a correction nobody has answered yet; only its asker may.</summary>
    public Task<Result> WithdrawAsync(Guid requestId, UserId requester, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            StoredRequest? found = await FindAsync(requestId, ct).ConfigureAwait(false);
            if (found is null || found.RequesterId != requester.Value)
            {
                return Result.Failure(NotFound());
            }

            DateTimeOffset now = clock.StoredNow();
            int changed = await db.Database.ExecuteSqlAsync(
                $"update identity.subject_request set state = 'withdrawn', closed_at = {now} where id = {requestId} and kind = 'correct' and state in ('received','in_progress')",
                ct).ConfigureAwait(false);
            if (changed == 0)
            {
                return Result.Failure(NotOpen());
            }

            await AuditAsync(Withdrawn, requestId, new UserId(found.SubjectId), ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>The copy, for whoever asked for it, while it's kept; each download is audited.</summary>
    public async Task<Result<SubjectCopyFile>> DownloadAsync(Guid requestId, UserId requester, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.UtcNow;
        Guid r = requester.Value;
        CopyRow? copy = await db.InTransactionAsync(ct => db.Database.SqlQuery<CopyRow>(
                $"""
                 select subject_user_id as "SubjectId", artifact as "Bytes", created_at as "CreatedAt"
                   from identity.subject_request
                  where id = {requestId} and requested_by_user_id = {r} and kind = 'export'
                    and artifact is not null and artifact_expires_at > {now}
                 """).FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        if (copy is null)
        {
            return Result<SubjectCopyFile>.Failure(Error.NotFound("subject_request.no_copy", "There's no copy like that to download: it may have been removed after a week."));
        }

        await db.InTransactionAsync(async ct =>
        {
            await AuditAsync(Downloaded, requestId, new UserId(copy.SubjectId), ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        string day = TimeZoneInfo.ConvertTime(copy.CreatedAt, tenant.TimeZone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return Result<SubjectCopyFile>.Success(new SubjectCopyFile(copy.Bytes, $"brighttime-data-{day}.zip"));
    }

    // ---- the county's list -----------------------------------------------------------------

    /// <summary>The requests on the county's list: open ones, soonest due first; or every one, newest first.</summary>
    public async Task<IReadOnlyList<SubjectRequestQueueItem>> QueueAsync(UserId reader, bool openOnly, CancellationToken cancellationToken = default)
    {
        List<StoredRequest> found = await db.InTransactionAsync(ct => (openOnly
                ? db.Database.SqlQueryRaw<StoredRequest>(Select + " where q.state in ('received','in_progress') order by q.due_at")
                : db.Database.SqlQueryRaw<StoredRequest>(Select + " order by q.created_at desc limit 200")).ToListAsync(ct), cancellationToken)
            .ConfigureAwait(false);
        DateTimeOffset now = clock.UtcNow;
        return [.. found.Select(q => new SubjectRequestQueueItem(
            q.Id, q.Kind, q.State, q.Requester, q.SubjectId != q.RequesterId ? q.SubjectName : null, q.Details, q.Note,
            q.CreatedAt, q.DueAt, q.ClosedAt, q.State is "received" or "in_progress" && q.DueAt < now,
            q.HandledBy is not null, q.HandledBy == reader.Value, q.RequesterId == reader.Value || q.SubjectId == reader.Value))];
    }

    /// <summary>Takes on a correction, so others on the list see someone has it.</summary>
    public Task<Result> TakeAsync(Guid requestId, UserId organiser, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            Result<StoredRequest> found = await CorrectionFor(requestId, organiser, ct).ConfigureAwait(false);
            if (!found.IsSuccess)
            {
                return Result.Failure(found.Error);
            }

            Guid by = organiser.Value;
            int changed = await db.Database.ExecuteSqlAsync(
                $"update identity.subject_request set state = 'in_progress', handled_by = {by} where id = {requestId} and state = 'received'", ct).ConfigureAwait(false);
            if (changed == 0)
            {
                return Result.Failure(NotOpen());
            }

            await AuditAsync(Taken, requestId, new UserId(found.Value.SubjectId), ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>
    /// Answers a correction: <paramref name="done"/> says what was changed, else why it wasn't. The
    /// asker reads the note and is told.
    /// </summary>
    public Task<Result> AnswerAsync(Guid requestId, bool done, string? note, UserId organiser, CancellationToken cancellationToken = default)
    {
        string text = note?.Trim() ?? "";
        if (text.Length is 0 or > MaxNote)
        {
            return Task.FromResult(Result.Failure(Error.Validation("subject_request.note",
                done ? $"Say what was corrected, in up to {MaxNote} characters." : $"Say why it wasn't corrected, in up to {MaxNote} characters.")));
        }

        return db.InTransactionAsync(async ct =>
        {
            Result<StoredRequest> found = await CorrectionFor(requestId, organiser, ct).ConfigureAwait(false);
            if (!found.IsSuccess)
            {
                return Result.Failure(found.Error);
            }

            string state = done ? "completed" : "rejected";
            Guid by = organiser.Value;
            DateTimeOffset now = clock.StoredNow();
            int changed = await db.Database.ExecuteSqlAsync(
                $"""
                 update identity.subject_request
                    set state = {state}, note = {text}, closed_at = {now}, handled_by = coalesce(handled_by, {by})
                  where id = {requestId} and state in ('received','in_progress')
                 """, ct).ConfigureAwait(false);
            if (changed == 0)
            {
                return Result.Failure(NotOpen());
            }

            await AuditAsync(done ? Completed : Rejected, requestId, new UserId(found.Value.SubjectId), ct).ConfigureAwait(false);
            await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                found.Value.RequesterId, NotificationKind, "notify.subject_request." + state,
                new Dictionary<string, string>(StringComparer.Ordinal),
                "/account/data", $"subject_request.{state}:{requestId:N}"), ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>Removes a copy whose week is up (the worker, when its time comes); returns whether it did.</summary>
    public Task<bool> ExpireAsync(Guid requestId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            Guid? subject = await db.Database.SqlQuery<Guid?>(
                    $"""
                     update identity.subject_request set artifact = null
                      where id = {requestId} and artifact is not null and artifact_expires_at <= {now}
                     returning subject_user_id as "Value"
                     """).ToListAsync(ct).ConfigureAwait(false) is [{ } s] ? s : null;
            if (subject is null)
            {
                return false;
            }

            await AuditAsync(Expired, requestId, new UserId(subject.Value), ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    // ---- helpers ---------------------------------------------------------------------------

    /// <summary>
    /// A request with its asker named (an adult's email, else their user name) and a child
    /// profile's given name; the rest of each query is a constant, with its values as parameters.
    /// </summary>
    private const string Select =
        """
        select q.id as "Id", q.kind as "Kind", q.state as "State", q.subject_user_id as "SubjectId", q.requested_by_user_id as "RequesterId",
               coalesce(case when ru.account_kind = 'adult' then ru.email::text end, ru.user_name::text) as "Requester",
               (select c.claim_value from identity.app_user_claim c where c.user_id = q.subject_user_id and c.claim_type = 'given_name' limit 1) as "SubjectName",
               q.details as "Details", q.note as "Note", q.created_at as "CreatedAt", q.due_at as "DueAt", q.closed_at as "ClosedAt",
               q.handled_by as "HandledBy", q.artifact is not null as "HasCopy", q.artifact_expires_at as "ExpiresAt"
          from identity.subject_request q
          join identity.app_user ru on ru.id = q.requested_by_user_id
        """;

    private Task<StoredRequest?> FindAsync(Guid requestId, CancellationToken ct) =>
        db.Database.SqlQueryRaw<StoredRequest>(Select + " where q.id = {0}", requestId).FirstOrDefaultAsync(ct);

    // A correction on the list, and not about the organiser or asked by them: nobody answers their own.
    private async Task<Result<StoredRequest>> CorrectionFor(Guid requestId, UserId organiser, CancellationToken ct)
    {
        StoredRequest? found = await FindAsync(requestId, ct).ConfigureAwait(false);
        if (found is null || found.Kind != Correct)
        {
            return Result<StoredRequest>.Failure(NotFound());
        }

        return found.RequesterId == organiser.Value || found.SubjectId == organiser.Value
            ? Result<StoredRequest>.Failure(Error.Forbidden("subject_request.own", "Another of the county's organisers answers a request about you."))
            : Result<StoredRequest>.Success(found);
    }

    private Task AuditAsync(string action, Guid requestId, UserId subject, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "subject_request",
            SubjectIds = [requestId, subject.Value],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static Error NotFound() => Error.NotFound("subject_request.not_found", "There's no such request.");

    private static Error NotOpen() => Error.Conflict("subject_request.not_open", "That request has already been answered or withdrawn.");

    private sealed record StoredRequest(
        Guid Id, string Kind, string State, Guid SubjectId, Guid RequesterId, string Requester, string? SubjectName, string? Details, string? Note,
        DateTimeOffset CreatedAt, DateTimeOffset DueAt, DateTimeOffset? ClosedAt, Guid? HandledBy, bool HasCopy, DateTimeOffset? ExpiresAt);

    private sealed record CopyRow(Guid SubjectId, byte[] Bytes, DateTimeOffset CreatedAt);
}

/// <summary>A copy's week is up (D163): the worker removes its file.</summary>
public sealed record CopyExpires(Guid RequestId)
{
    public const string JobType = "identity.subject_copy_expires";

    public string UniqueKey => $"{JobType}:{RequestId:N}";
}

/// <summary>Removes a copy when its time comes.</summary>
public sealed class CopyExpiresHandler(SubjectRequests requests) : IJobHandler
{
    public static string JobType => CopyExpires.JobType;

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await requests.ExpireAsync(context.ReadPayload<CopyExpires>().RequestId, cancellationToken).ConfigureAwait(false);
    }
}

public static class SubjectRequestModule
{
    /// <summary>Subject requests (D163), for the API and the website. Needs the Identity context and queries.</summary>
    public static IServiceCollection AddSubjectRequests(this IServiceCollection services)
    {
        services.AddScoped<SubjectRequests>();
        return services;
    }

    /// <summary>The worker's half: removing each copy when its week is up.</summary>
    public static IServiceCollection AddSubjectRequestJobs(this IServiceCollection services)
    {
        services.AddScoped<SubjectRequests>();
        services.AddJobHandler<CopyExpiresHandler>();
        return services;
    }
}

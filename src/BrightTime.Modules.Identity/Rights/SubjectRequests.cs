using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Privacy;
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
/// is set while a copy can still be downloaded. A deletion's <see cref="DueAt"/> is when it's
/// carried out, and <see cref="HeldFor"/> what it waits on (<see cref="ErasureHolds"/>), if anything.
/// <see cref="Idle"/> when the retention sweep asked for it, the household unused (D186).
/// </summary>
public sealed record SubjectRequestView(
    Guid Id, string Kind, string State, bool ForChild, string? SubjectName, string? Details, string? Note,
    DateTimeOffset CreatedAt, DateTimeOffset DueAt, DateTimeOffset? ClosedAt, DateTimeOffset? AvailableUntil, IReadOnlyList<string>? HeldFor = null,
    bool Idle = false);

/// <summary>
/// A request on the county's list (D163). <see cref="Requester"/> is the asker's email (an adult)
/// or user name (a young person); <see cref="SubjectName"/> is a child profile's name when a
/// guardian asked about one, else null. <see cref="HandledByMe"/> when the reader took it on.
/// <see cref="Idle"/> when the retention sweep asked for it, the household unused (D186).
/// </summary>
public sealed record SubjectRequestQueueItem(
    Guid Id, string Kind, string State, string Requester, string? SubjectName, string? Details, string? Note,
    DateTimeOffset CreatedAt, DateTimeOffset DueAt, DateTimeOffset? ClosedAt, bool Overdue, bool Taken, bool HandledByMe, bool Own,
    IReadOnlyList<string>? HeldFor = null, bool Idle = false);

/// <summary>A copy of a person's data, for whoever asked for it.</summary>
public sealed record SubjectCopyFile(byte[] Bytes, string FileName);

/// <summary>
/// Requests about a person's own data (D163): a copy of everything kept about them, made at once
/// and kept for whoever asked for <see cref="AvailableDays"/> days; or a correction, which the
/// county's organisers (<c>subject_request.fulfil</c>) take on and answer within
/// <see cref="DueDays"/> days; or a deletion (D164), carried out by the worker after
/// <see cref="DeleteWaitDays"/> days unless withdrawn, and put off a day at a time while anything
/// holds it. A verified guardian who may see what a child profile does asks for that child's.
/// The retention sweep asks for an idle household's owner's (D186), due <see cref="IdleNoticeDays"/>
/// days on, withdrawn when it falls due if anyone in the household has signed in since.
/// Every step is audited, each download too.
/// </summary>
/// <remarks>
/// The copy itself is made by the host, which can reach every module (<c>SubjectCopies</c> in the
/// API); this keeps the request, its file, and who may have it. Asking needs a recent sign-in,
/// so the request is verified as it's made.
/// </remarks>
public sealed class SubjectRequests(IdentityDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock, IIdentityQueries identity)
    : IHouseholdDeletions
{
    public const string Copied = "identity.subject_request.copied";
    public const string Asked = "identity.subject_request.asked";
    public const string Downloaded = "identity.subject_request.downloaded";
    public const string Withdrawn = "identity.subject_request.withdrawn";
    public const string Taken = "identity.subject_request.taken";
    public const string Completed = "identity.subject_request.completed";
    public const string Rejected = "identity.subject_request.rejected";
    public const string Expired = "identity.subject_request.expired";
    public const string Held = "identity.subject_request.held";
    public const string Erasing = "identity.subject_request.erasing";
    public const string AccountErased = "identity.subject_request.erased";
    public const string Replayed = "identity.subject_request.replayed";

    /// <summary>The notification kind (<c>ck_notification_kind</c>).</summary>
    public const string NotificationKind = "subject_request";

    public const string Export = "export";
    public const string Correct = "correct";
    public const string Delete = "delete";

    public const int DueDays = 30;
    public const int AvailableDays = 7;
    public const int CopyGapHours = 24;
    public const int MinDetails = 10;
    public const int MaxDetails = 2000;
    public const int MaxNote = 1000;
    public const int DeleteWaitDays = 14;

    /// <summary>The notice an idle household's deletion gives (D186).</summary>
    public const int IdleNoticeDays = 30;

    /// <summary>A request the retention sweep made (D186); a person's own are <c>person</c>.</summary>
    public const string RetentionOrigin = "retention";

    /// <summary>The audit detail of an idle household's deletion withdrawn because someone signed in (D186).</summary>
    public const string BySignIn = "sign_in";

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
            q.CreatedAt, q.DueAt, q.ClosedAt, q.HasCopy && q.ExpiresAt > now ? q.ExpiresAt : null, q.HeldFor, q.Origin == RetentionOrigin))];
    }

    /// <summary>Withdraws a correction nobody has answered yet, or a deletion not yet begun; only its asker may.</summary>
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
                $"""
                 update identity.subject_request set state = 'withdrawn', closed_at = {now}, held_for = null
                  where id = {requestId} and ((kind = 'correct' and state in ('received','in_progress')) or (kind = 'delete' and state = 'received'))
                 """,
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

    // ---- deletion (D164) ---------------------------------------------------------------------

    /// <summary>
    /// Asks for an account to be deleted in <see cref="DeleteWaitDays"/> days: the person's own, or
    /// a child profile's. <paramref name="holds"/> is what would hold it now, shown to the asker so
    /// they can see to it. The worker's job is booked for the day; a young person's guardians are
    /// told, and so is the asker. Signing the person out everywhere is the host's part.
    /// </summary>
    public async Task<Result<SubjectRequestView>> AskDeletionAsync(
        UserId subject, UserId requester, IReadOnlyList<string> holds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(holds);
        Guid id = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        Guid s = subject.Value;
        Guid r = requester.Value;
        DateTimeOffset now = clock.StoredNow();
        DateTimeOffset due = now.AddDays(DeleteWaitDays);
        string[]? held = holds.Count == 0 ? null : [.. holds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        Result asked = await db.InTransactionAsync(async ct =>
        {
            bool open = await db.Database.SqlQuery<bool>(
                $"""
                 select exists (select 1 from identity.subject_request
                                 where subject_user_id = {s} and kind = 'delete' and state in ('received','in_progress')) as "Value"
                 """).SingleAsync(ct).ConfigureAwait(false);
            if (open)
            {
                return Result.Failure(Error.Conflict("subject_request.already_asked", "This account is already to be deleted."));
            }

            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into identity.subject_request (id, tenant_id, subject_user_id, requested_by_user_id, kind, state, verified_at, due_at, held_for, created_at)
                 values ({id}, {tenantId}, {s}, {r}, 'delete', 'received', {now}, {due}, {held}, {now})
                 """, ct).ConfigureAwait(false);
            await BookErasureAsync(id, due, ct).ConfigureAwait(false);
            await AuditAsync(Asked, id, subject, ct, ("kind", Delete)).ConfigureAwait(false);

            Dictionary<string, string> day = new(StringComparer.Ordinal) { ["date"] = DayOf(due) };
            await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                r, NotificationKind, s == r ? "notify.subject_request.delete_asked" : "notify.subject_request.child_delete_asked",
                day, "/account/data", $"subject_request.delete_asked:{id:N}"), ct).ConfigureAwait(false);
            if (s == r)
            {
                List<Guid> guardians = await db.Database.SqlQuery<Guid>(
                    $"""
                     select g.guardian_user_id as "Value" from identity.guardian_link g join identity.app_user u on u.id = g.child_user_id
                      where g.child_user_id = {s} and g.status = 'verified' and u.account_kind = 'youth'
                     """).ToListAsync(ct).ConfigureAwait(false);
                foreach (Guid guardian in guardians)
                {
                    await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                        guardian, NotificationKind, "notify.subject_request.youth_delete_asked", day,
                        "/account", $"subject_request.youth_delete_asked:{id:N}:{guardian:N}"), ct).ConfigureAwait(false);
                }
            }

            return Result.Success();
        }, cancellationToken).ConfigureAwait(false);
        return asked.IsSuccess
            ? Result<SubjectRequestView>.Success((await MineAsync(requester, cancellationToken).ConfigureAwait(false)).Single(v => v.Id == id))
            : Result<SubjectRequestView>.Failure(asked.Error);
    }

    /// <summary>
    /// Books a deletion of each idle household's owner's account (D186), asked in the owner's name
    /// so they can keep it, due <see cref="IdleNoticeDays"/> days on; each of the household's
    /// grown-ups is emailed and notified. See <see cref="IHouseholdDeletions.AskIdleAsync"/> for
    /// which are passed over.
    /// </summary>
    public async Task<int> AskIdleAsync(IReadOnlyList<IdleHousehold> households, DateTimeOffset idleSince, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(households);
        if (households.Count == 0)
        {
            return 0;
        }

        Guid[] owners = [.. households.Select(h => h.Owner.Value).Distinct()];
        Guid[] everyone = [.. households.SelectMany(h => h.Others.Select(o => o.Value)).Concat(owners).Distinct()];
        Guid tenantId = tenant.TenantId.Value;
        DateTimeOffset now = clock.StoredNow();
        DateTimeOffset due = now.AddDays(IdleNoticeDays);
        DateOnly day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due, tenant.TimeZone).DateTime);
        return await db.InTransactionAsync(async ct =>
        {
            // Made or used since: signed in, or a session renewed, as the app does while it's used.
            HashSet<Guid> used = [.. await db.Database.SqlQuery<Guid>(
                $"""
                 select u.id as "Value" from identity.app_user u
                  where u.id = any({everyone})
                    and (u.created_at >= {idleSince} or u.last_login_at >= {idleSince}
                         or exists (select 1 from identity.refresh_token r where r.user_id = u.id and r.issued_at >= {idleSince}))
                 """).ToListAsync(ct).ConfigureAwait(false)];
            // An owner who asked for anything about their data since, or has a deletion open, is
            // left alone: keeping the account last time counts as using it.
            HashSet<Guid> askable = [.. await db.Database.SqlQuery<Guid>(
                $"""
                 select u.id as "Value" from identity.app_user u
                  where u.id = any({owners}) and u.account_kind = 'adult' and u.status = 'active' and u.deleted_at is null
                    and not exists (select 1 from identity.subject_request q
                                     where q.subject_user_id = u.id and q.kind = 'delete' and q.state in ('received','in_progress'))
                    and not exists (select 1 from identity.subject_request q
                                     where (q.subject_user_id = u.id or q.requested_by_user_id = u.id)
                                       and greatest(q.created_at, q.closed_at) >= {idleSince})
                 """).ToListAsync(ct).ConfigureAwait(false)];
            HashSet<Guid> adults = [.. await db.Database.SqlQuery<Guid>(
                $"""
                 select u.id as "Value" from identity.app_user u
                  where u.id = any({everyone}) and u.account_kind = 'adult' and u.status = 'active' and u.deleted_at is null
                 """).ToListAsync(ct).ConfigureAwait(false)];

            int booked = 0;
            HashSet<Guid> asked = [];
            foreach (IdleHousehold household in households)
            {
                Guid owner = household.Owner.Value;
                Guid[] others = [.. household.Others.Select(o => o.Value).Where(o => o != owner).Distinct()];
                if (!askable.Contains(owner) || used.Contains(owner) || others.Any(used.Contains) || !asked.Add(owner))
                {
                    continue;
                }

                Guid id = UuidV7.NewId();
                Guid[]? watched = others.Length == 0 ? null : others;
                await db.Database.ExecuteSqlAsync(
                    $"""
                     insert into identity.subject_request (id, tenant_id, subject_user_id, requested_by_user_id, kind, state, verified_at, due_at,
                                                           origin, watched_user_ids, created_at)
                     values ({id}, {tenantId}, {owner}, {owner}, 'delete', 'received', {now}, {due}, {RetentionOrigin}, {watched}, {now})
                     """, ct).ConfigureAwait(false);
                await BookErasureAsync(id, due, ct).ConfigureAwait(false);
                await AuditAsync(Asked, id, household.Owner, ct, ("kind", Delete), ("origin", RetentionOrigin)).ConfigureAwait(false);

                Dictionary<string, string> date = new(StringComparer.Ordinal) { ["date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
                foreach (Guid person in others.Where(adults.Contains).Prepend(owner))
                {
                    bool isOwner = person == owner;
                    IdleHouseholdNotice notice = new(id, person, isOwner, day);
                    await db.EnqueueJobAsync(new JobRequest
                    {
                        JobType = IdleHouseholdNotice.JobType,
                        TenantId = tenant.TenantId,
                        Payload = notice,
                        UniqueKey = notice.UniqueKey,
                    }, ct).ConfigureAwait(false);
                    await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                        person, NotificationKind, isOwner ? "notify.subject_request.idle_household" : "notify.subject_request.idle_household_member",
                        date, isOwner ? "/account/data" : "/account", $"subject_request.idle_household:{id:N}:{person:N}"), ct).ConfigureAwait(false);
                }

                booked++;
            }

            return booked;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// When an idle household's deletion falls due (D186): withdraws it, audited, if the owner or
    /// anyone else in the household has signed in, or renewed a session, since it was booked.
    /// True when it was withdrawn; a person's own deletion is never touched.
    /// </summary>
    public Task<bool> KeepIfUsedAsync(Guid requestId, UserId subject, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            int changed = await db.Database.ExecuteSqlAsync(
                $"""
                 update identity.subject_request q set state = 'withdrawn', closed_at = {now}, held_for = null
                  where q.id = {requestId} and q.kind = 'delete' and q.state = 'received' and q.origin = {RetentionOrigin}
                    and exists (select 1 from identity.app_user u
                                 where (u.id = q.subject_user_id or u.id = any(coalesce(q.watched_user_ids, array[]::uuid[])))
                                   and (u.last_login_at > q.verified_at
                                        or exists (select 1 from identity.refresh_token r where r.user_id = u.id and r.issued_at > q.verified_at)))
                 """, ct).ConfigureAwait(false);
            if (changed > 0)
            {
                await AuditAsync(Withdrawn, requestId, subject, ct, ("by", BySignIn)).ConfigureAwait(false);
            }

            return changed > 0;
        }, cancellationToken);
    }

    /// <summary>A deletion the worker should carry on with: received and due, or already begun; else null.</summary>
    public Task<DeletionDue?> DeletionDueAsync(Guid requestId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(ct => db.Database.SqlQuery<DeletionDue>(
            $"""
             select id as "Id", subject_user_id as "SubjectId", requested_by_user_id as "RequesterId", state as "State"
               from identity.subject_request
              where id = {requestId} and kind = 'delete'
                and (state = 'in_progress' or (state = 'received' and due_at <= {now}))
             """).FirstOrDefaultAsync(ct), cancellationToken);
    }

    /// <summary>
    /// Puts a due deletion off a day because something holds it: what does is kept for the asker
    /// and the county, audited when it changes, and the job booked again.
    /// </summary>
    public Task HoldAsync(Guid requestId, UserId subject, IReadOnlyList<string> holds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(holds);
        string[] held = [.. holds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        DateTimeOffset again = clock.StoredNow().AddDays(1);
        return db.InTransactionAsync(async ct =>
        {
            int changed = await db.Database.ExecuteSqlAsync(
                $"""
                 update identity.subject_request set held_for = {held}
                  where id = {requestId} and state = 'received' and held_for is distinct from {held}
                 """, ct).ConfigureAwait(false);
            if (changed > 0)
            {
                await AuditAsync(Held, requestId, subject, ct, ("held_for", string.Join(',', held))).ConfigureAwait(false);
            }

            await BookErasureAsync(requestId, again, ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken);
    }

    /// <summary>Begins a deletion: from now it can't be withdrawn, and the worker sees it through.</summary>
    public Task<bool> BeginErasingAsync(Guid requestId, UserId subject, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            int changed = await db.Database.ExecuteSqlAsync(
                $"update identity.subject_request set state = 'in_progress', held_for = null where id = {requestId} and state = 'received'", ct).ConfigureAwait(false);
            if (changed > 0)
            {
                await AuditAsync(Erasing, requestId, subject, ct).ConfigureAwait(false);
            }

            return changed > 0;
        }, cancellationToken);

    /// <summary>
    /// Closes a deletion once everything is erased. Audited by the request alone, so the entry
    /// doesn't lead back to the person; a guardian who asked for a child profile's is told.
    /// </summary>
    public Task FinishErasingAsync(DeletionDue due, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(due);
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            int changed = await db.Database.ExecuteSqlAsync(
                $"update identity.subject_request set state = 'completed', closed_at = {now} where id = {due.Id} and state = 'in_progress'", ct).ConfigureAwait(false);
            if (changed == 0)
            {
                return 0;
            }

            await audit.RecordInTransactionAsync(db, new AuditAccess
            {
                Action = AccountErased,
                SubjectKind = "subject_request",
                SubjectIds = [due.Id],
            }, ct).ConfigureAwait(false);
            if (due.RequesterId != due.SubjectId)
            {
                await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                    due.RequesterId, NotificationKind, "notify.subject_request.child_deleted",
                    new Dictionary<string, string>(StringComparer.Ordinal), "/account/data", $"subject_request.child_deleted:{due.Id:N}"), ct).ConfigureAwait(false);
            }

            return 0;
        }, cancellationToken);
    }

    /// <summary>
    /// After a restore (D173): a deletion the erasure ledger says was carried out, which this
    /// database doesn't have as completed, is put back in progress (or written again, if the
    /// backup is older than the request) and its job booked for now. In progress, it's erased
    /// without asking about holds again: it was erased once already.
    /// </summary>
    public Task<ReplayedDeletion> ReplayDeletionAsync(Guid requestId, UserId subject, UserId requester, CancellationToken cancellationToken = default)
    {
        Guid tenantId = tenant.TenantId.Value;
        Guid s = subject.Value;
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            bool account = await db.Database.SqlQuery<bool>(
                $"""select exists (select 1 from identity.app_user where id = {s}) as "Value" """).SingleAsync(ct).ConfigureAwait(false);
            if (!account)
            {
                // Made after the backup was taken, or another tenant's: there's nothing here to erase.
                return ReplayedDeletion.NoAccount;
            }

            string? state = await db.Database.SqlQuery<string?>(
                $"""select state as "Value" from identity.subject_request where id = {requestId} and kind = 'delete' """).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (state == "completed")
            {
                return ReplayedDeletion.AlreadyErased;
            }

            if (state is null)
            {
                // Asked for after the backup was taken: written again, as it was being erased.
                Guid r = await db.Database.SqlQuery<bool>(
                    $"""select exists (select 1 from identity.app_user where id = {requester.Value}) as "Value" """).SingleAsync(ct).ConfigureAwait(false)
                    ? requester.Value
                    : s;
                await db.Database.ExecuteSqlAsync(
                    $"""
                     insert into identity.subject_request (id, tenant_id, subject_user_id, requested_by_user_id, kind, state, verified_at, due_at, created_at)
                     values ({requestId}, {tenantId}, {s}, {r}, 'delete', 'in_progress', {now.AddSeconds(-1)}, {now}, {now})
                     """, ct).ConfigureAwait(false);
            }
            else
            {
                await db.Database.ExecuteSqlAsync(
                    $"""
                     update identity.subject_request set state = 'in_progress', held_for = null, closed_at = null, note = null
                      where id = {requestId}
                     """, ct).ConfigureAwait(false);
            }

            // A job already booked for later (the request's own day, in the restored database) is moved to now.
            EraseSubject job = new(requestId);
            await db.Database.ExecuteSqlAsync(
                $"update platform.job set run_after = {now} where unique_key = {job.UniqueKey} and state = 'ready'", ct).ConfigureAwait(false);
            await BookErasureAsync(requestId, now, ct).ConfigureAwait(false);
            await AuditAsync(Replayed, requestId, subject, ct, ("was", state ?? "missing")).ConfigureAwait(false);
            return ReplayedDeletion.Booked;
        }, cancellationToken);
    }

    private Task<bool> BookErasureAsync(Guid requestId, DateTimeOffset at, CancellationToken ct)
    {
        EraseSubject job = new(requestId);
        return db.EnqueueJobAsync(new JobRequest
        {
            JobType = EraseSubject.JobType,
            TenantId = tenant.TenantId,
            Payload = job,
            UniqueKey = job.UniqueKey,
            RunAfter = at,
        }, ct);
    }

    private string DayOf(DateTimeOffset at) =>
        TimeZoneInfo.ConvertTime(at, tenant.TimeZone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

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
            q.HandledBy is not null, q.HandledBy == reader.Value, q.RequesterId == reader.Value || q.SubjectId == reader.Value, q.HeldFor,
            q.Origin == RetentionOrigin))];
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
               q.handled_by as "HandledBy", q.artifact is not null as "HasCopy", q.artifact_expires_at as "ExpiresAt", q.held_for as "HeldFor",
               q.origin as "Origin"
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
        DateTimeOffset CreatedAt, DateTimeOffset DueAt, DateTimeOffset? ClosedAt, Guid? HandledBy, bool HasCopy, DateTimeOffset? ExpiresAt, string[]? HeldFor,
        string Origin);

    private sealed record CopyRow(Guid SubjectId, byte[] Bytes, DateTimeOffset CreatedAt);
}

/// <summary>What replaying a ledgered deletion did (D173).</summary>
public enum ReplayedDeletion
{
    /// <summary>Put back in progress and its erase job booked for now.</summary>
    Booked,

    /// <summary>This database has it completed already: the backup is newer than the deletion.</summary>
    AlreadyErased,

    /// <summary>The account isn't in this database: made after the backup, so nothing to erase.</summary>
    NoAccount,
}

/// <summary>A deletion the worker may carry on with (D164).</summary>
public sealed record DeletionDue(Guid Id, Guid SubjectId, Guid RequesterId, string State);

/// <summary>A deletion's day has come (D164), or come again after a hold.</summary>
public sealed record EraseSubject(Guid RequestId)
{
    public const string JobType = "identity.subject_erase";

    public string UniqueKey => $"{JobType}:{RequestId:N}";
}

/// <summary>
/// Carries out a deletion when its day comes (D164). If anything holds it, it's put off a day.
/// Otherwise every module erases the person's records, the account last, and the audit log's
/// entries about them are pseudonymised (Q5). Each step leaves the same result run twice, so a
/// failure part-way is finished on the job's next try. The deletion is written in the erasure
/// ledger (D173) before the request is closed: one the database calls completed is in the ledger.
/// </summary>
public sealed class EraseSubjectHandler(
    SubjectRequests requests, IEnumerable<ISubjectErasure> erasures, IdentityDbContext db, IErasureLedger ledger, IClock clock) : IJobHandler
{
    public static string JobType => EraseSubject.JobType;

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        DeletionDue? due = await requests.DeletionDueAsync(context.ReadPayload<EraseSubject>().RequestId, cancellationToken).ConfigureAwait(false);
        if (due is null)
        {
            return;
        }

        UserId person = new(due.SubjectId);
        if (due.State == "received" && await requests.KeepIfUsedAsync(due.Id, person, cancellationToken).ConfigureAwait(false))
        {
            // An idle household's (D186), and someone in it has signed in since: it's kept.
            return;
        }

        List<ISubjectErasure> modules = [.. erasures.OrderBy(e => e.Name == IdentitySubjectErasure.ModuleName).ThenBy(e => e.Name, StringComparer.Ordinal)];
        if (due.State == "received")
        {
            List<string> holds = [];
            foreach (ISubjectErasure module in modules)
            {
                holds.AddRange(await module.HoldsAsync(person, cancellationToken).ConfigureAwait(false));
            }

            if (holds.Count > 0)
            {
                await requests.HoldAsync(due.Id, person, holds, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!await requests.BeginErasingAsync(due.Id, person, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        foreach (ISubjectErasure module in modules)
        {
            await module.EraseAsync(person, cancellationToken).ConfigureAwait(false);
        }

        await AuditPseudonyms.PseudonymiseAsync(db, person, cancellationToken).ConfigureAwait(false);
        TenantId tenant = context.TenantId ?? throw new InvalidOperationException("An erase job runs in a tenant.");
        await ledger.RecordAsync(new ErasureRecord(tenant.Value, due.Id, due.SubjectId, due.RequesterId, clock.UtcNow), cancellationToken).ConfigureAwait(false);
        await requests.FinishErasingAsync(due, cancellationToken).ConfigureAwait(false);
    }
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
    /// <summary>
    /// Subject requests (D163), for the API and the website. Needs the Identity context and
    /// queries; asking for a deletion (<see cref="AccountDeletions"/>) needs every module's
    /// <see cref="ISubjectErasure"/> and <see cref="SignIn.TokenSessions"/> too.
    /// </summary>
    public static IServiceCollection AddSubjectRequests(this IServiceCollection services)
    {
        services.AddScoped<SubjectRequests>();
        services.AddScoped<AccountDeletions>();
        return services;
    }

    /// <summary>
    /// The worker's half: removing each copy when its week is up, and carrying out deletions
    /// (D164), which needs every module's <see cref="ISubjectErasure"/> registered too.
    /// </summary>
    public static IServiceCollection AddSubjectRequestJobs(this IServiceCollection services)
    {
        services.AddScoped<SubjectRequests>();
        services.AddScoped<IHouseholdDeletions>(sp => sp.GetRequiredService<SubjectRequests>());
        services.AddJobHandler<CopyExpiresHandler>();
        services.AddJobHandler<EraseSubjectHandler>();
        services.AddScoped<ISubjectErasure, IdentitySubjectErasure>();
        return services;
    }
}

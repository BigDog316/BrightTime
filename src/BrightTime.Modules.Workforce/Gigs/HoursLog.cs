using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BrightTime.Modules.Workforce.Gigs;

/// <summary>Hours a mentor logs (D133): the day, how long, and what they did, with a note for the organisation.</summary>
public sealed record HoursInput(DateOnly WorkedOn, int Minutes, string? Activity, string? Note);

/// <summary>
/// One hours entry. <see cref="Status"/> is <see cref="HoursStatuses"/>'s; <see cref="Editable"/> is
/// whether the mentor can still change it (not approved, and the assignment open for logging).
/// </summary>
public sealed record HoursEntry(
    Guid Id,
    Guid AssignmentId,
    DateOnly WorkedOn,
    int Minutes,
    string? Activity,
    string? Note,
    string Status,
    DateTimeOffset SubmittedAt,
    DateTimeOffset? DecidedAt,
    string? RejectedReason,
    bool Editable);

/// <summary>
/// An assignment's hours, newest day first. <see cref="LogFrom"/> and <see cref="LogUntil"/> are the
/// days the mentor can log now; both null when they can't (suspended, or ended more than
/// <see cref="HoursLog.GraceDays"/> days ago), with <see cref="Closed"/> saying why.
/// </summary>
public sealed record AssignmentHours(AssignmentView Assignment, IReadOnlyList<HoursEntry> Entries, DateOnly? LogFrom, DateOnly? LogUntil, string? Closed);

/// <summary>An assignment with the hours on it waiting for the organisation, oldest first.</summary>
public sealed record HoursToApprove(AssignmentView Assignment, IReadOnlyList<HoursEntry> Pending);

/// <summary>
/// Hours (M6, D133): a mentor logs the hours they work on an assignment, and the organisation's
/// programme staff and admins approve or reject them.
/// </summary>
/// <remarks>
/// <para>
/// <b>When:</b> on an active assignment, for a day from its start to today, at most
/// <see cref="DaysBack"/> days back; once it has ended, for <see cref="GraceDays"/> more days, for
/// days up to its end. Not while it's suspended: logging is part of the youth-facing work the
/// suspension stops. One entry per day and activity, and no more than 16 hours on a day.
/// </para>
/// <para>
/// <b>Deciding:</b> staff approve an entry, or all of an assignment's waiting ones, or reject one
/// with a reason the mentor is told. No one decides on their own hours. An approved entry is fixed;
/// a waiting or rejected one the mentor can edit, which submits it again, or withdraw.
/// </para>
/// <para>
/// Logging, editing and withdrawing need <c>hours.log</c>, and deciding <c>hours.approve</c> for
/// the organisation; the caller checks them. Each is audited.
/// </para>
/// </remarks>
public sealed class HoursLog(
    WorkforceDbContext db,
    ITenantContext tenant,
    AuditTrail audit,
    IClock clock,
    Assignments assignments)
{
    public const string Logged = "workforce.hours.logged";
    public const string Edited = "workforce.hours.edited";
    public const string Withdrawn = "workforce.hours.withdrawn";
    public const string Approved = "workforce.hours.approved";
    public const string Rejected = "workforce.hours.rejected";

    /// <summary>How far back an entry may be dated.</summary>
    public const int DaysBack = 60;

    /// <summary>How long after an assignment ends its last hours can still be logged.</summary>
    public const int GraceDays = 14;

    /// <summary>The most on one day, all activities together (<c>ck_hours_minutes</c> caps one entry the same).</summary>
    public const int MaxMinutesPerDay = 960;

    public const int MaxActivity = 100;
    public const int MaxNote = 1000;
    public const int MaxReason = 1000;

    /// <summary>Why an assignment isn't open for logging: suspended, or ended past the grace.</summary>
    public const string ClosedSuspended = "suspended";
    public const string ClosedEnded = "ended";
    public const string ClosedNotStarted = "not_started";

    // ---- the mentor's ------------------------------------------------------------------------

    /// <summary>One of the mentor's assignments with its hours and the days open for logging.</summary>
    public Task<Result<AssignmentHours>> MineAsync(UserId mentor, Guid assignmentId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigAssignmentRecord? a = await db.GigAssignments.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == assignmentId && x.MentorUserId == mentor.Value, ct).ConfigureAwait(false);
            return a is null
                ? Result<AssignmentHours>.Failure(NoAssignment())
                : Result<AssignmentHours>.Success(await HoursAsync(a, forMentor: true, ct).ConfigureAwait(false));
        }, cancellationToken);

    /// <summary>Logs hours on one of the mentor's assignments; the entry waits for the organisation.</summary>
    public Task<Result<Guid>> LogAsync(UserId mentor, Guid assignmentId, HoursInput input, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(input);
            GigAssignmentRecord? a = await db.GigAssignments.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == assignmentId && x.MentorUserId == mentor.Value, ct).ConfigureAwait(false);
            if (a is null)
            {
                return Result<Guid>.Failure(NoAssignment());
            }

            if (await CheckAsync(a, input, null, ct).ConfigureAwait(false) is { } refused)
            {
                return Result<Guid>.Failure(refused);
            }

            DateTimeOffset now = clock.StoredNow();
            HoursLogRecord entry = new()
            {
                Id = UuidV7.NewId(),
                TenantId = tenant.TenantId.Value,
                AssignmentId = a.Id,
                WorkedOn = input.WorkedOn,
                Minutes = (short)input.Minutes,
                Activity = Clean(input.Activity),
                Note = Clean(input.Note),
                SubmittedAt = now,
                UpdatedAt = now,
            };
            db.Hours.Add(entry);
            if (!await SavedAsync(ct).ConfigureAwait(false))
            {
                return Result<Guid>.Failure(Duplicate());
            }

            await AuditAsync(Logged, entry, a, ct, ("day", Day(entry.WorkedOn)), ("minutes", entry.Minutes.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            return Result<Guid>.Success(entry.Id);
        }, cancellationToken);

    /// <summary>Changes a waiting or rejected entry, which submits it again; an approved one is fixed.</summary>
    public Task<Result> EditAsync(UserId mentor, Guid entryId, HoursInput input, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(input);
            (HoursLogRecord? entry, GigAssignmentRecord? a) = await MentorsEntryAsync(mentor, entryId, ct).ConfigureAwait(false);
            if (entry is null || a is null)
            {
                return Result.Failure(NoEntry());
            }

            if (entry.ApprovedAt is not null)
            {
                return Result.Failure(AlreadyApproved());
            }

            if (await CheckAsync(a, input, entry.Id, ct).ConfigureAwait(false) is { } refused)
            {
                return Result.Failure(refused);
            }

            DateTimeOffset now = clock.StoredNow();
            entry.WorkedOn = input.WorkedOn;
            entry.Minutes = (short)input.Minutes;
            entry.Activity = Clean(input.Activity);
            entry.Note = Clean(input.Note);
            entry.SubmittedAt = now;
            entry.UpdatedAt = now;
            entry.RejectedAt = null;
            entry.RejectedBy = null;
            entry.RejectedReason = null;
            if (!await SavedAsync(ct).ConfigureAwait(false))
            {
                return Result.Failure(Duplicate());
            }

            await AuditAsync(Edited, entry, a, ct, ("day", Day(entry.WorkedOn)), ("minutes", entry.Minutes.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>Takes back a waiting or rejected entry. Allowed while the assignment is suspended or past its grace: it only removes.</summary>
    public Task<Result> WithdrawAsync(UserId mentor, Guid entryId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            (HoursLogRecord? entry, GigAssignmentRecord? a) = await MentorsEntryAsync(mentor, entryId, ct).ConfigureAwait(false);
            if (entry is null || a is null)
            {
                return Result.Failure(NoEntry());
            }

            if (entry.ApprovedAt is not null)
            {
                return Result.Failure(AlreadyApproved());
            }

            db.Hours.Remove(entry);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Withdrawn, entry, a, ct, ("day", Day(entry.WorkedOn))).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    // ---- the organisation's ------------------------------------------------------------------

    /// <summary>The organisation's assignments with hours waiting, the longest waiting first.</summary>
    public Task<IReadOnlyList<HoursToApprove>> WaitingAsync(OrganisationId org, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<HoursToApprove>>(async ct =>
        {
            var waiting = await (
                from h in db.Hours.AsNoTracking()
                join a in db.GigAssignments.AsNoTracking() on h.AssignmentId equals a.Id
                where a.OrgId == org.Value && h.ApprovedAt == null && h.RejectedAt == null
                select new { Entry = h, Assignment = a }).ToListAsync(ct).ConfigureAwait(false);
            List<GigAssignmentRecord> rows = [.. waiting.Select(w => w.Assignment).DistinctBy(a => a.Id)];
            Dictionary<Guid, AssignmentView> views = (await assignments.ViewsAsync(rows, ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
            return [.. waiting.GroupBy(w => w.Assignment.Id)
                .Select(g => new HoursToApprove(views[g.Key], [.. g.Select(w => Entry(w.Entry, false)).OrderBy(e => e.SubmittedAt).ThenBy(e => e.WorkedOn)]))
                .OrderBy(h => h.Pending[0].SubmittedAt).ThenBy(h => h.Assignment.Id)];
        }, cancellationToken);

    /// <summary>One of the organisation's assignments with all its hours.</summary>
    public Task<Result<AssignmentHours>> ForAssignmentAsync(OrganisationId org, Guid assignmentId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigAssignmentRecord? a = await db.GigAssignments.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == assignmentId && x.OrgId == org.Value, ct).ConfigureAwait(false);
            return a is null
                ? Result<AssignmentHours>.Failure(NoAssignment())
                : Result<AssignmentHours>.Success(await HoursAsync(a, forMentor: false, ct).ConfigureAwait(false));
        }, cancellationToken);

    /// <summary>Approves one waiting entry.</summary>
    public Task<Result> ApproveAsync(OrganisationId org, Guid entryId, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            (HoursLogRecord? entry, GigAssignmentRecord? a) = await OrgEntryAsync(org, entryId, ct).ConfigureAwait(false);
            if (entry is null || a is null)
            {
                return Result.Failure(NoEntry());
            }

            if (Undecidable(entry, a, actor) is { } refused)
            {
                return Result.Failure(refused);
            }

            await ApproveAsync(entry, a, actor, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>Approves every waiting entry on one of the organisation's assignments; returns how many.</summary>
    public Task<Result<int>> ApproveAllAsync(OrganisationId org, Guid assignmentId, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigAssignmentRecord? a = await db.GigAssignments.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == assignmentId && x.OrgId == org.Value, ct).ConfigureAwait(false);
            if (a is null)
            {
                return Result<int>.Failure(NoAssignment());
            }

            if (a.MentorUserId == actor.Value)
            {
                return Result<int>.Failure(OwnHours());
            }

            List<HoursLogRecord> waiting = await db.Hours
                .Where(h => h.AssignmentId == a.Id && h.ApprovedAt == null && h.RejectedAt == null)
                .OrderBy(h => h.WorkedOn).ToListAsync(ct).ConfigureAwait(false);
            foreach (HoursLogRecord entry in waiting)
            {
                await ApproveAsync(entry, a, actor, ct).ConfigureAwait(false);
            }

            return Result<int>.Success(waiting.Count);
        }, cancellationToken);

    /// <summary>Rejects one waiting entry with a reason, and tells the mentor.</summary>
    public Task<Result> RejectAsync(OrganisationId org, Guid entryId, string? reason, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            string? why = Clean(reason);
            if (why is null || why.Length > MaxReason)
            {
                return Result.Failure(Error.Validation("hours.reason", $"Say why, in up to {MaxReason} characters: the mentor reads it."));
            }

            (HoursLogRecord? entry, GigAssignmentRecord? a) = await OrgEntryAsync(org, entryId, ct).ConfigureAwait(false);
            if (entry is null || a is null)
            {
                return Result.Failure(NoEntry());
            }

            if (Undecidable(entry, a, actor) is { } refused)
            {
                return Result.Failure(refused);
            }

            DateTimeOffset now = clock.StoredNow();
            entry.RejectedAt = now;
            entry.RejectedBy = actor.Value;
            entry.RejectedReason = why;
            entry.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Rejected, entry, a, ct, ("day", Day(entry.WorkedOn))).ConfigureAwait(false);

            string gig = await db.Gigs.AsNoTracking().Where(g => g.Id == a.GigId).Select(g => g.Title).FirstAsync(ct).ConfigureAwait(false);
            Dictionary<string, string> words = new(StringComparer.Ordinal) { ["gig"] = gig, ["day"] = Day(entry.WorkedOn) };
            await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                a.MentorUserId, Assignments.NoticeKind, "notify.hours.rejected", words, $"/gigs/{a.GigId:D}",
                $"hours_log.rejected:{entry.Id:N}:{now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}"), ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    // ---- the rules ---------------------------------------------------------------------------

    /// <summary>
    /// The days an assignment is open for logging on <paramref name="today"/>, or why it isn't:
    /// active from its start (at most <see cref="DaysBack"/> back) to today; ended, the same up to
    /// its end for <see cref="GraceDays"/> days; suspended, not at all.
    /// </summary>
    public static (DateOnly From, DateOnly Until)? Window(string status, DateOnly startedOn, DateOnly? endedOn, DateOnly today, out string? closed)
    {
        closed = null;
        if (status == GigAssignmentStatuses.Suspended)
        {
            closed = ClosedSuspended;
            return null;
        }

        DateOnly until = today;
        if (endedOn is { } ended)
        {
            if (today > ended.AddDays(GraceDays))
            {
                closed = ClosedEnded;
                return null;
            }

            until = ended < today ? ended : today;
        }

        DateOnly from = startedOn > today.AddDays(-DaysBack) ? startedOn : today.AddDays(-DaysBack);
        if (from > until)
        {
            closed = ClosedNotStarted;
            return null;
        }

        return (from, until);
    }

    private async Task<Error?> CheckAsync(GigAssignmentRecord a, HoursInput input, Guid? editing, CancellationToken ct)
    {
        if (Window(a.Status, a.StartedOn, a.EndedOn, clock.TodayIn(tenant.TimeZone), out string? closed) is not { } window)
        {
            return closed switch
            {
                ClosedSuspended => Error.Conflict("hours.suspended", "The assignment is suspended: hours can't be logged on it until the organisation resumes it."),
                ClosedEnded => Error.Conflict("hours.closed", $"The assignment ended more than {GraceDays} days ago: its hours are closed."),
                _ => Error.Conflict("hours.not_started", "The assignment hasn't started yet."),
            };
        }

        if (input.Minutes is < 1 or > MaxMinutesPerDay)
        {
            return Error.Validation("hours.minutes", "From a minute to 16 hours.");
        }

        if (input.WorkedOn < window.From || input.WorkedOn > window.Until)
        {
            return Error.Validation("hours.day", $"A day from {Day(window.From)} to {Day(window.Until)}.");
        }

        if (Clean(input.Activity) is { Length: > MaxActivity })
        {
            return Error.Validation("hours.activity", $"What you did, in up to {MaxActivity} characters.");
        }

        if (Clean(input.Note) is { Length: > MaxNote })
        {
            return Error.Validation("hours.note", $"A note of up to {MaxNote} characters.");
        }

        int others = await db.Hours.Where(h => h.AssignmentId == a.Id && h.WorkedOn == input.WorkedOn && h.Id != editing)
            .SumAsync(h => (int)h.Minutes, ct).ConfigureAwait(false);
        return others + input.Minutes > MaxMinutesPerDay
            ? Error.Validation("hours.day_total", "No more than 16 hours on one day, all activities together.")
            : null;
    }

    private static Error? Undecidable(HoursLogRecord entry, GigAssignmentRecord a, UserId actor) =>
        a.MentorUserId == actor.Value ? OwnHours()
        : entry.ApprovedAt is not null || entry.RejectedAt is not null ? Error.Conflict("hours.decided", "Those hours have been decided on. A rejected entry comes back once the mentor changes it.")
        : null;

    // ---- helpers -----------------------------------------------------------------------------

    private async Task ApproveAsync(HoursLogRecord entry, GigAssignmentRecord a, UserId actor, CancellationToken ct)
    {
        DateTimeOffset now = clock.StoredNow();
        entry.ApprovedAt = now;
        entry.ApprovedBy = actor.Value;
        entry.UpdatedAt = now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await AuditAsync(Approved, entry, a, ct, ("day", Day(entry.WorkedOn)), ("minutes", entry.Minutes.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
    }

    private async Task<AssignmentHours> HoursAsync(GigAssignmentRecord a, bool forMentor, CancellationToken ct)
    {
        AssignmentView view = (await assignments.ViewsAsync([a], ct).ConfigureAwait(false))[0];
        (DateOnly From, DateOnly Until)? window = Window(a.Status, a.StartedOn, a.EndedOn, clock.TodayIn(tenant.TimeZone), out string? closed);
        List<HoursLogRecord> rows = await db.Hours.AsNoTracking().Where(h => h.AssignmentId == a.Id)
            .OrderByDescending(h => h.WorkedOn).ThenBy(h => h.Activity).ToListAsync(ct).ConfigureAwait(false);
        return new AssignmentHours(view, [.. rows.Select(h => Entry(h, forMentor && window is not null))], window?.From, window?.Until, closed);
    }

    private async Task<(HoursLogRecord?, GigAssignmentRecord?)> MentorsEntryAsync(UserId mentor, Guid entryId, CancellationToken ct)
    {
        HoursLogRecord? entry = await db.Hours.FirstOrDefaultAsync(h => h.Id == entryId, ct).ConfigureAwait(false);
        GigAssignmentRecord? a = entry is null ? null
            : await db.GigAssignments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == entry.AssignmentId && x.MentorUserId == mentor.Value, ct).ConfigureAwait(false);
        return a is null ? (null, null) : (entry, a);
    }

    private async Task<(HoursLogRecord?, GigAssignmentRecord?)> OrgEntryAsync(OrganisationId org, Guid entryId, CancellationToken ct)
    {
        HoursLogRecord? entry = await db.Hours.FirstOrDefaultAsync(h => h.Id == entryId, ct).ConfigureAwait(false);
        GigAssignmentRecord? a = entry is null ? null
            : await db.GigAssignments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == entry.AssignmentId && x.OrgId == org.Value, ct).ConfigureAwait(false);
        return a is null ? (null, null) : (entry, a);
    }

    private async Task<bool> SavedAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    internal static string StatusOf(HoursLogRecord h) =>
        h.ApprovedAt is not null ? HoursStatuses.Approved : h.RejectedAt is not null ? HoursStatuses.Rejected : HoursStatuses.Pending;

    private static HoursEntry Entry(HoursLogRecord h, bool open) =>
        new(h.Id, h.AssignmentId, h.WorkedOn, h.Minutes, h.Activity, h.Note, StatusOf(h), h.SubmittedAt,
            h.ApprovedAt ?? h.RejectedAt, h.RejectedReason, open && h.ApprovedAt is null);

    private static string? Clean(string? text) => text?.Trim() is { Length: > 0 } t ? t : null;

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private Task AuditAsync(string action, HoursLogRecord entry, GigAssignmentRecord a, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "hours_log",
            SubjectIds = [entry.Id, a.Id, a.MentorUserId],
            ActorOrgId = new OrganisationId(a.OrgId),
            Detail = detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static Error NoAssignment() => Error.NotFound("hours.no_assignment", "There's no such assignment.");

    private static Error NoEntry() => Error.NotFound("hours.no_entry", "There are no such hours.");

    private static Error AlreadyApproved() => Error.Conflict("hours.approved", "Approved hours are fixed.");

    private static Error OwnHours() => Error.Forbidden("hours.own", "No one decides on their own hours.");

    private static Error Duplicate() => Error.Conflict("hours.duplicate", "There's an entry for that day and activity already: change it instead.");
}

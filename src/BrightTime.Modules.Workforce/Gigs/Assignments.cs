using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BrightTime.Modules.Workforce.Gigs;

/// <summary>Whether a mentor passes an assignment's two gates now (D132): cleared for the gig's organisation, and every course required held.</summary>
public sealed record AssignmentGate(bool Cleared, IReadOnlyList<string> CoursesMissing)
{
    public bool Holds => Cleared && CoursesMissing.Count == 0;

    /// <summary>The gates that don't hold, as <c>suspended_for</c> names them.</summary>
    public IReadOnlyList<string> Failing =>
        [.. new[] { Cleared ? null : AssignmentGates.Clearance, CoursesMissing.Count == 0 ? null : AssignmentGates.Training }.OfType<string>()];
}

/// <summary>
/// A mentor on a gig (D132). <see cref="ClearanceVerifiedAt"/> and <see cref="TrainingVerifiedAt"/>
/// are when the gates were last found to hold; <see cref="SuspendedFor"/> names those that stopped.
/// <see cref="ApprovedMinutes"/> and <see cref="PendingMinutes"/> total its hours (D133): approved,
/// and waiting for the organisation.
/// </summary>
public sealed record AssignmentView(
    Guid Id,
    Guid GigId,
    string GigTitle,
    Guid OrgId,
    string Organisation,
    Guid MentorUserId,
    string MentorName,
    string Status,
    DateOnly StartedOn,
    DateOnly? EndedOn,
    DateTimeOffset? ClearanceVerifiedAt,
    DateTimeOffset? TrainingVerifiedAt,
    DateTimeOffset? SuspendedAt,
    IReadOnlyList<string> SuspendedFor,
    string? EndNote,
    int ApprovedMinutes,
    int PendingMinutes);

/// <summary>An accepted offer not yet started, with whether the gates hold now.</summary>
public sealed record AwaitingStart(Guid ApplicationId, Guid MentorUserId, string MentorName, AssignmentGate Gate);

/// <summary>A gig's assignments, running first, and the accepted offers waiting to start.</summary>
public sealed record GigAssignments(IReadOnlyList<AssignmentView> Assignments, IReadOnlyList<AwaitingStart> Waiting);

/// <summary>
/// Assignments (M6, D132): a mentor on a gig, started by the organisation's staff from an accepted
/// offer. It goes active only while both gates hold, and the schema refuses otherwise
/// (<c>ck_gig_assignment_gates</c>): the mentor holds a current clearance of each kind the county
/// requires, recorded by the gig's own organisation or for the whole county, and every course
/// required (the gig's, and the county's blocking courses for mentors, in their grace).
/// </summary>
/// <remarks>
/// <para>
/// The nightly sweep (<see cref="AssignmentSweepHandler"/>) checks every active assignment again
/// just after midnight in the county's time and suspends any whose gates no longer hold, so a
/// clearance that expires overnight takes the mentor off by morning with no one acting. Staff
/// resume it once both hold again; that checks them afresh.
/// </para>
/// <para>
/// Ending one early gives its opening back: a filled gig goes to paused, for the organisation to
/// open again if it wants another mentor. Starting, resuming and ending need <c>gigs.decide</c>
/// for the organisation; the caller checks it.
/// </para>
/// </remarks>
public sealed class Assignments(
    WorkforceDbContext db,
    ITenantContext tenant,
    AuditTrail audit,
    IClock clock,
    IDirectoryQueries directory,
    Gigs gigs)
{
    public const string Started = "workforce.gig_assignment.started";
    public const string Resumed = "workforce.gig_assignment.resumed";
    public const string Suspended = "workforce.gig_assignment.suspended";
    public const string Ended = "workforce.gig_assignment.ended";

    /// <summary>The notice kind both sides get when an assignment is suspended (<c>ck_notification_kind</c>).</summary>
    public const string NoticeKind = "gig_decision";

    public const int MaxEndNote = 1000;

    /// <summary>How far back a start may be dated: an assignment recorded a little late.</summary>
    public const int StartDaysBack = 30;

    // ---- the organisation's ------------------------------------------------------------------

    /// <summary>The gig's assignments, running first and then newest, and its accepted offers waiting to start, with their gates now.</summary>
    public Task<Result<GigAssignments>> ForGigAsync(OrganisationId org, Guid gigId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigRecord? gig = await db.Gigs.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gigId && g.OrgId == org.Value, ct).ConfigureAwait(false);
            if (gig is null)
            {
                return Result<GigAssignments>.Failure(NoGig());
            }

            List<GigAssignmentRecord> rows = await db.GigAssignments.AsNoTracking().Where(a => a.GigId == gigId).ToListAsync(ct).ConfigureAwait(false);
            List<Guid> started = [.. rows.Where(a => a.ApplicationId != null).Select(a => a.ApplicationId!.Value)];
            List<GigApplicationRecord> accepted = await db.GigApplications.AsNoTracking()
                .Where(a => a.GigId == gigId && a.State == GigApplicationStates.Accepted && !started.Contains(a.Id))
                .OrderBy(a => a.AppliedAt).ToListAsync(ct).ConfigureAwait(false);
            Dictionary<Guid, string> names = await NamesAsync([.. accepted.Select(a => a.MentorUserId)], ct).ConfigureAwait(false);

            List<AwaitingStart> waiting = [];
            foreach (GigApplicationRecord a in accepted)
            {
                waiting.Add(new AwaitingStart(a.Id, a.MentorUserId, names.GetValueOrDefault(a.MentorUserId, ""), await GateAsync(new UserId(a.MentorUserId), gig, ct).ConfigureAwait(false)));
            }

            return Result<GigAssignments>.Success(new GigAssignments(await ViewsAsync(rows, ct).ConfigureAwait(false), waiting));
        }, cancellationToken);

    /// <summary>
    /// Starts an accepted offer as an assignment on <paramref name="startsOn"/>, once both gates
    /// hold; the verified times are now. Refused with what's missing otherwise.
    /// </summary>
    public Task<Result<Guid>> StartAsync(OrganisationId org, Guid applicationId, DateOnly startsOn, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigApplicationRecord? application = await db.GigApplications.AsNoTracking().FirstOrDefaultAsync(a => a.Id == applicationId, ct).ConfigureAwait(false);
            GigRecord? gig = application is null ? null
                : await db.Gigs.AsNoTracking().FirstOrDefaultAsync(g => g.Id == application.GigId && g.OrgId == org.Value, ct).ConfigureAwait(false);
            if (application is null || gig is null)
            {
                return Result<Guid>.Failure(Error.NotFound("gigs.no_application", "There's no such application."));
            }

            if (application.State != GigApplicationStates.Accepted)
            {
                return Result<Guid>.Failure(Error.Conflict("gigs.not_accepted", "An assignment starts from an offer the mentor has accepted."));
            }

            if (gig.Status == GigStatuses.Closed)
            {
                return Result<Guid>.Failure(Error.Conflict("gigs.closed", "A closed gig stays as it was."));
            }

            DateOnly today = clock.TodayIn(tenant.TimeZone);
            if (startsOn < today.AddDays(-StartDaysBack) || startsOn > today.AddYears(1))
            {
                return Result<Guid>.Failure(Error.Validation("gigs.start_date", $"A start from {StartDaysBack} days ago to a year ahead."));
            }

            if (await db.GigAssignments.AnyAsync(a => a.ApplicationId == applicationId, ct).ConfigureAwait(false))
            {
                return Result<Guid>.Failure(Error.Conflict("gigs.already_started", "That offer has its assignment already."));
            }

            AssignmentGate gate = await GateAsync(new UserId(application.MentorUserId), gig, ct).ConfigureAwait(false);
            if (Refusal(gate) is { } refused)
            {
                return Result<Guid>.Failure(refused);
            }

            DateTimeOffset now = clock.StoredNow();
            GigAssignmentRecord assignment = new()
            {
                Id = UuidV7.NewId(),
                TenantId = tenant.TenantId.Value,
                GigId = gig.Id,
                MentorUserId = application.MentorUserId,
                OrgId = org.Value,
                ApplicationId = applicationId,
                StartedOn = startsOn,
                Status = GigAssignmentStatuses.Active,
                ClearanceVerifiedAt = now,
                TrainingVerifiedAt = now,
                StartedBy = actor.Value,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.GigAssignments.Add(assignment);
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return Result<Guid>.Failure(Error.Conflict("gigs.already_started", "That offer has its assignment already."));
            }

            await AuditAsync(Started, assignment, ct, ("starts", startsOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).ConfigureAwait(false);
            return Result<Guid>.Success(assignment.Id);
        }, cancellationToken);

    /// <summary>Makes a suspended assignment active again, once both gates hold; the verified times are now.</summary>
    public Task<Result> ResumeAsync(OrganisationId org, Guid assignmentId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigAssignmentRecord? assignment = await db.GigAssignments.FirstOrDefaultAsync(a => a.Id == assignmentId && a.OrgId == org.Value, ct).ConfigureAwait(false);
            GigRecord? gig = assignment is null ? null : await db.Gigs.AsNoTracking().FirstOrDefaultAsync(g => g.Id == assignment.GigId, ct).ConfigureAwait(false);
            if (assignment is null || gig is null)
            {
                return Result.Failure(NoAssignment());
            }

            if (assignment.Status != GigAssignmentStatuses.Suspended)
            {
                return Result.Failure(Error.Conflict("gigs.not_suspended", "Only a suspended assignment resumes."));
            }

            AssignmentGate gate = await GateAsync(new UserId(assignment.MentorUserId), gig, ct).ConfigureAwait(false);
            if (Refusal(gate) is { } refused)
            {
                return Result.Failure(refused);
            }

            DateTimeOffset now = clock.StoredNow();
            assignment.Status = GigAssignmentStatuses.Active;
            assignment.ClearanceVerifiedAt = now;
            assignment.TrainingVerifiedAt = now;
            assignment.SuspendedAt = null;
            assignment.SuspendedFor = [];
            assignment.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Resumed, assignment, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>
    /// Ends a running assignment, completed or early, on <paramref name="endedOn"/> (from its start
    /// to today). Ending early gives the opening back.
    /// </summary>
    public Task<Result> EndAsync(OrganisationId org, Guid assignmentId, string outcome, DateOnly endedOn, string? note, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            if (!GigAssignmentStatuses.Endings.Contains(outcome, StringComparer.Ordinal))
            {
                return Result.Failure(Error.Validation("gigs.outcome", "An assignment is completed, or ended early."));
            }

            string? text = note?.Trim() is { Length: > 0 } t ? t : null;
            if (text is { Length: > MaxEndNote })
            {
                return Result.Failure(Error.Validation("gigs.note", $"A note of up to {MaxEndNote} characters."));
            }

            GigAssignmentRecord? assignment = await db.GigAssignments.FirstOrDefaultAsync(a => a.Id == assignmentId && a.OrgId == org.Value, ct).ConfigureAwait(false);
            if (assignment is null)
            {
                return Result.Failure(NoAssignment());
            }

            if (!GigAssignmentStatuses.Running.Contains(assignment.Status, StringComparer.Ordinal))
            {
                return Result.Failure(Error.Conflict("gigs.ended", "That assignment has ended."));
            }

            if (endedOn < assignment.StartedOn || endedOn > clock.TodayIn(tenant.TimeZone))
            {
                return Result.Failure(Error.Validation("gigs.end_date", "An assignment ends on or after its start, and not after today."));
            }

            assignment.Status = outcome;
            assignment.EndedOn = endedOn;
            assignment.EndedBy = actor.Value;
            assignment.EndNote = text;
            assignment.SuspendedAt = null;
            assignment.SuspendedFor = [];
            assignment.UpdatedAt = clock.StoredNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (outcome == GigAssignmentStatuses.EndedEarly)
            {
                // The opening is free again; a filled gig waits paused for the organisation to reopen it.
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"update workforce.gig set filled_count = filled_count - 1, status = case when status = 'filled' then 'paused' else status end, updated_at = now() where id = {assignment.GigId} and filled_count > 0",
                    ct).ConfigureAwait(false);
            }

            await AuditAsync(Ended, assignment, ct, ("outcome", outcome)).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    // ---- the mentor's ------------------------------------------------------------------------

    /// <summary>The mentor's assignments, running first and then newest.</summary>
    public Task<IReadOnlyList<AssignmentView>> MineAsync(UserId mentor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<AssignmentView>>(async ct =>
        {
            List<GigAssignmentRecord> rows = await db.GigAssignments.AsNoTracking().Where(a => a.MentorUserId == mentor.Value).ToListAsync(ct).ConfigureAwait(false);
            return await ViewsAsync(rows, ct).ConfigureAwait(false);
        }, cancellationToken);

    // ---- the sweep ---------------------------------------------------------------------------

    /// <summary>
    /// Checks every active assignment's gates and suspends those that no longer hold, telling the
    /// mentor and the organisation's owners and admins. Returns how many were suspended.
    /// </summary>
    public Task<int> SuspendLapsedAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            List<GigAssignmentRecord> active = await db.GigAssignments.Where(a => a.Status == GigAssignmentStatuses.Active)
                .OrderBy(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
            List<Guid> ids = [.. active.Select(a => a.GigId).Distinct()];
            Dictionary<Guid, GigRecord> byId = await db.Gigs.AsNoTracking().Where(g => ids.Contains(g.Id)).ToDictionaryAsync(g => g.Id, ct).ConfigureAwait(false);
            DateTimeOffset now = clock.StoredNow();
            DateOnly today = clock.TodayIn(tenant.TimeZone);
            int suspended = 0;
            foreach (GigAssignmentRecord a in active)
            {
                GigRecord gig = byId[a.GigId];
                AssignmentGate gate = await GateAsync(new UserId(a.MentorUserId), gig, ct).ConfigureAwait(false);
                if (gate.Holds)
                {
                    continue;
                }

                a.Status = GigAssignmentStatuses.Suspended;
                a.SuspendedAt = now;
                a.SuspendedFor = [.. gate.Failing];
                a.UpdatedAt = now;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await AuditAsync(Suspended, a, ct, ("for", string.Join(',', gate.Failing))).ConfigureAwait(false);
                await TellAsync(a, gig, today, ct).ConfigureAwait(false);
                suspended++;
            }

            return suspended;
        }, cancellationToken);

    // ---- helpers -----------------------------------------------------------------------------

    /// <summary>The gates for a mentor on a gig now, judged as the match judges them.</summary>
    private async Task<AssignmentGate> GateAsync(UserId mentor, GigRecord gig, CancellationToken ct)
    {
        GigMatch match = await gigs.MatchNowAsync(mentor, gig, ct).ConfigureAwait(false);
        return new AssignmentGate(match.Explanation.Cleared, match.Explanation.CoursesMissing);
    }

    private static Error? Refusal(AssignmentGate gate) =>
        !gate.Cleared ? Error.Precondition("gigs.not_cleared",
                "The mentor isn't cleared for this organisation: a current clearance of each kind the county requires, recorded here or for the whole county.")
        : gate.CoursesMissing.Count > 0 ? Error.Precondition("gigs.not_trained",
                "The mentor hasn't done the training required: " + string.Join(", ", gate.CoursesMissing) + ".")
        : null;

    /// <summary>The mentor and the organisation's owners and admins, in the inbox. The admins' notice names the gig, not the person.</summary>
    private async Task TellAsync(GigAssignmentRecord a, GigRecord gig, DateOnly today, CancellationToken ct)
    {
        string org = await directory.GetOrganisationNameAsync(new OrganisationId(a.OrgId), ct).ConfigureAwait(false) ?? "";
        string day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Dictionary<string, string> words = new(StringComparer.Ordinal) { ["gig"] = gig.Title, ["organisation"] = org };
        await db.PublishAsync(tenant.TenantId, new NotificationRequested(
            a.MentorUserId, NoticeKind, "notify.gigs.suspended", words, $"/gigs/{gig.Id:D}", $"gig_assignment.suspended:{a.Id:N}:{day}"), ct).ConfigureAwait(false);

        IReadOnlyList<OrganisationMembership> members = await directory.GetOrganisationMembersAsync(new OrganisationId(a.OrgId), ct).ConfigureAwait(false);
        foreach (Guid admin in members.Where(m => m.OrgRole is "owner" or "admin").Select(m => m.UserId.Value).Distinct())
        {
            await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                admin, NoticeKind, "notify.gigs.suspended_org", words, $"/provider/orgs/{a.OrgId:D}/gigs/{gig.Id:D}",
                $"gig_assignment.suspended:{a.Id:N}:{day}:{admin:N}"), ct).ConfigureAwait(false);
        }
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        List<Guid> ids = [.. people.Distinct()];
        return await db.MentorProfiles.AsNoTracking().Where(p => ids.Contains(p.UserId)).ToDictionaryAsync(p => p.UserId, p => p.DisplayName ?? "", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Views of <paramref name="rows"/>, running first and then newest, with their gig, organisation,
    /// mentor and hours totals. Called inside a transaction (here and by <see cref="HoursLog"/>).
    /// </summary>
    internal async Task<IReadOnlyList<AssignmentView>> ViewsAsync(IReadOnlyList<GigAssignmentRecord> rows, CancellationToken ct)
    {
        List<Guid> ids = [.. rows.Select(a => a.Id)];
        List<Guid> gigIds = [.. rows.Select(a => a.GigId).Distinct()];
        Dictionary<Guid, string> titles = await db.Gigs.AsNoTracking().Where(g => gigIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Title, ct).ConfigureAwait(false);
        Dictionary<Guid, string> orgs = [];
        foreach (Guid org in rows.Select(a => a.OrgId).Distinct())
        {
            orgs[org] = await directory.GetOrganisationNameAsync(new OrganisationId(org), ct).ConfigureAwait(false) ?? "";
        }

        Dictionary<Guid, string> names = await NamesAsync([.. rows.Select(a => a.MentorUserId)], ct).ConfigureAwait(false);
        var totals = (await db.Hours.AsNoTracking().Where(h => ids.Contains(h.AssignmentId) && h.RejectedAt == null)
                .GroupBy(h => new { h.AssignmentId, Approved = h.ApprovedAt != null })
                .Select(g => new { g.Key.AssignmentId, g.Key.Approved, Minutes = g.Sum(h => (int)h.Minutes) })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(t => t.AssignmentId);
        return [.. rows.OrderBy(a => GigAssignmentStatuses.Running.Contains(a.Status) ? 0 : 1).ThenByDescending(a => a.StartedOn).ThenBy(a => a.Id)
            .Select(a => new AssignmentView(
                a.Id, a.GigId, titles.GetValueOrDefault(a.GigId, ""), a.OrgId, orgs[a.OrgId], a.MentorUserId, names.GetValueOrDefault(a.MentorUserId, ""),
                a.Status, a.StartedOn, a.EndedOn, a.ClearanceVerifiedAt, a.TrainingVerifiedAt, a.SuspendedAt, a.SuspendedFor, a.EndNote,
                totals[a.Id].Where(t => t.Approved).Sum(t => t.Minutes), totals[a.Id].Where(t => !t.Approved).Sum(t => t.Minutes)))];
    }

    private Task AuditAsync(string action, GigAssignmentRecord a, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "gig_assignment",
            SubjectIds = [a.Id, a.MentorUserId],
            ActorOrgId = new OrganisationId(a.OrgId),
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static Error NoGig() => Error.NotFound("gigs.no_gig", "There's no such gig.");

    private static Error NoAssignment() => Error.NotFound("gigs.no_assignment", "There's no such assignment.");
}

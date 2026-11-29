using System.Globalization;
using System.Text.Json;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.Modules.Workforce.Mentors;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.Modules.Workforce.Training;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BrightTime.Modules.Workforce.Gigs;

/// <summary>
/// A gig as an organisation writes it (D131). <see cref="AmountCents"/> is the hourly rate or the
/// stipend, by <see cref="CompensationKind"/>; <see cref="PayUnit"/> is what a stipend is paid per.
/// <see cref="ClosesOn"/> is the last day mentors can apply, in the county's time.
/// </summary>
public sealed record GigInput(
    string? Title,
    string? Description,
    string? CompensationKind,
    int? AmountCents,
    string? PayUnit,
    decimal? HoursPerWeek,
    DateOnly? StartsOn,
    DateOnly? EndsOn,
    int Openings,
    IReadOnlyList<Guid>? Skills,
    IReadOnlyList<Guid>? Courses,
    bool IsVirtual,
    Guid? NeighbourhoodId,
    DateOnly? ClosesOn);

/// <summary>A gig with what it asks for, named in the reader's language (D131). <see cref="Open"/> while mentors can apply.</summary>
public sealed record GigView(
    Guid Id,
    Guid OrgId,
    string Organisation,
    string Title,
    string Description,
    string CompensationKind,
    int? AmountCents,
    string? PayUnit,
    decimal? HoursPerWeek,
    DateOnly? StartsOn,
    DateOnly? EndsOn,
    int Openings,
    int Filled,
    IReadOnlyList<MentorTerm> Skills,
    IReadOnlyList<CourseRef> Courses,
    bool IsVirtual,
    Guid? NeighbourhoodId,
    string? Neighbourhood,
    string Status,
    DateOnly? ClosesOn,
    bool Open);

/// <summary>A gig in its organisation's list, with how many have applied and how many wait on a decision.</summary>
public sealed record GigRow(Guid Id, string Title, string Status, int Openings, int Filled, int Applications, int Waiting, DateOnly? ClosesOn);

/// <summary>One part of a match: its points of its most (D131).</summary>
public sealed record MatchFactor(string Key, int Points, int Max);

/// <summary>
/// Why a mentor and a gig match as they do (D131), shown to both sides. Four factors make the
/// score: skills (40), schedule (20), place (20) and training (20). Clearances aren't scored: they
/// are flagged, as are the gig's and the county's courses the mentor doesn't hold. <c>Cleared</c> is
/// as the gig's own organisation judges it: its record of the mentor, or a county-wide one (D132). No sensitive
/// attribute (age, gender, ethnicity, disability, where exactly they live) is an input.
/// <c>Place</c> is <c>online</c> (an online gig, and they'll meet online), <c>not_online</c> (an
/// online gig, and they won't), <c>same_neighbourhood</c>, <c>elsewhere</c>, or <c>unknown</c> (no
/// neighbourhood on one side).
/// </summary>
public sealed record MatchExplanation(
    IReadOnlyList<MatchFactor> Factors,
    IReadOnlyList<string> SkillsMatched,
    IReadOnlyList<string> SkillsMissing,
    IReadOnlyList<string> CoursesMissing,
    bool Cleared,
    bool HasFreeTimes,
    bool HoursFit,
    string Place);

/// <summary>A match's score out of 100, and why. <see cref="Ready"/> when nothing is flagged: cleared, with every course required.</summary>
public sealed record GigMatch(int Score, MatchExplanation Explanation)
{
    public bool Ready => Explanation.Cleared && Explanation.CoursesMissing.Count == 0;
}

/// <summary>An open gig as a mentor sees it: how they match, and where their application stands, if they've made one.</summary>
public sealed record MentorGig(GigView Gig, GigMatch Match, Guid? ApplicationId, string? ApplicationState);

/// <summary>
/// An application as the organisation sees it (D131): the mentor's name, words and address, their
/// note, the match now (clearances and training change) and its score when they applied.
/// </summary>
public sealed record GigApplicationView(
    Guid Id,
    Guid GigId,
    Guid MentorUserId,
    string MentorName,
    string? Headline,
    string? Email,
    string? CoverNote,
    string State,
    DateTimeOffset AppliedAt,
    DateTimeOffset? DecidedAt,
    string? DecisionNote,
    GigMatch Match,
    int? ScoreWhenApplied);

/// <summary>A mentor's own application, with its gig.</summary>
public sealed record MyGigApplication(Guid Id, GigView Gig, string State, DateTimeOffset AppliedAt, string? DecisionNote);

/// <summary>
/// The gig board (M6, D131). An organisation's admins post gigs (roles for mentors, paid or not),
/// open them to the county's mentors, pause and close them. Mentors see open gigs with how they
/// match, and apply with a note; the organisation's staff see the applications with the same
/// explanation and shortlist, offer or reject; the mentor accepts or declines an offer, or withdraws.
/// </summary>
/// <remarks>
/// <para>
/// A mentor missing a clearance or a course can still apply (Sam, 2026-11-28): the match says what
/// they're missing, to both sides, and the assignment that follows an accepted offer
/// (<see cref="Assignments"/>, D132) is refused until it's held. An accepted offer takes an opening;
/// the last fills the gig.
/// </para>
/// <para>
/// Posting needs <c>gigs.post</c> for the organisation as an admin, deciding needs
/// <c>gigs.decide</c>, and applying needs <c>gigs.apply</c>: the caller checks them. A mentor is
/// someone with a mentor's role at an organisation and a profile; young people don't apply.
/// </para>
/// </remarks>
public sealed class Gigs(
    WorkforceDbContext db,
    ITenantContext tenant,
    AuditTrail audit,
    IClock clock,
    IDirectoryQueries directory,
    IIdentityQueries identity,
    ITaxonomyQueries taxonomy,
    IGeographyQueries geography,
    IClearanceGate clearances,
    Training.Training training)
{
    public const string GigSaved = "workforce.gig.saved";
    public const string GigStatusSet = "workforce.gig.status_set";
    public const string Applied = "workforce.gig_application.submitted";
    public const string Withdrew = "workforce.gig_application.withdrawn";
    public const string Decided = "workforce.gig_application.decided";
    public const string OfferAccepted = "workforce.gig_application.accepted";
    public const string OfferDeclined = "workforce.gig_application.declined";
    public const string ApplicationsRead = "workforce.gig_applications.read";

    public const int MaxTitle = 120;
    public const int MaxDescription = 4000;
    public const int MaxNote = 2000;
    public const int MaxDecisionNote = 1000;
    public const int MaxOpenings = 50;
    public const int MaxSkills = 10;
    public const int MaxCourses = 5;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ---- the organisation's ------------------------------------------------------------------

    /// <summary>The organisation's gigs, newest first, with their applications counted.</summary>
    public Task<IReadOnlyList<GigRow>> ForOrganisationAsync(OrganisationId org, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<GigRow>>(async ct =>
        {
            List<GigRecord> gigs = await db.Gigs.AsNoTracking().Where(g => g.OrgId == org.Value)
                .OrderByDescending(g => g.CreatedAt).ThenBy(g => g.Id).ToListAsync(ct).ConfigureAwait(false);
            List<Guid> ids = [.. gigs.Select(g => g.Id)];
            var counts = await db.GigApplications.AsNoTracking().Where(a => ids.Contains(a.GigId))
                .GroupBy(a => a.GigId)
                .Select(g => new { g.Key, All = g.Count(a => a.State != GigApplicationStates.Withdrawn), Waiting = g.Count(a => a.State == GigApplicationStates.Submitted || a.State == GigApplicationStates.Shortlisted) })
                .ToDictionaryAsync(g => g.Key, ct).ConfigureAwait(false);
            return [.. gigs.Select(g => new GigRow(g.Id, g.Title, g.Status, g.Openings, g.FilledCount,
                counts.TryGetValue(g.Id, out var c) ? c.All : 0, counts.TryGetValue(g.Id, out var w) ? w.Waiting : 0, ClosesOn(g)))];
        }, cancellationToken);

    /// <summary>One of the organisation's gigs, in any state.</summary>
    public Task<GigView?> GetAsync(OrganisationId org, Guid gigId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigRecord? gig = await db.Gigs.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gigId && g.OrgId == org.Value, ct).ConfigureAwait(false);
            return gig is null ? null : (await ViewsAsync([gig], ct).ConfigureAwait(false))[0];
        }, cancellationToken);

    /// <summary>Writes a new gig as a draft, or changes one that isn't closed.</summary>
    public Task<Result<Guid>> SaveAsync(OrganisationId org, Guid? gigId, GigInput input, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(input);
            GigRecord? gig = null;
            if (gigId is { } id)
            {
                gig = await db.Gigs.FirstOrDefaultAsync(g => g.Id == id && g.OrgId == org.Value, ct).ConfigureAwait(false);
                if (gig is null)
                {
                    return Result<Guid>.Failure(NoGig());
                }

                if (gig.Status == GigStatuses.Closed)
                {
                    return Result<Guid>.Failure(Error.Conflict("gigs.closed", "A closed gig stays as it was."));
                }
            }

            Error? problem = await CheckAsync(input, gig?.FilledCount ?? 0, ct).ConfigureAwait(false);
            if (problem is not null)
            {
                return Result<Guid>.Failure(problem);
            }

            DateTimeOffset now = clock.StoredNow();
            if (gig is null)
            {
                gig = new GigRecord
                {
                    Id = UuidV7.NewId(),
                    TenantId = tenant.TenantId.Value,
                    OrgId = org.Value,
                    Title = "",
                    Description = "",
                    CompensationKind = GigCompensation.Volunteer,
                    Status = GigStatuses.Draft,
                    CreatedBy = actor.Value,
                    CreatedAt = now,
                };
                db.Gigs.Add(gig);
            }

            string kind = input.CompensationKind!;
            gig.Title = input.Title!.Trim();
            gig.Description = input.Description!.Trim();
            gig.CompensationKind = kind;
            gig.PayRateCents = kind == GigCompensation.Hourly ? input.AmountCents : null;
            gig.StipendCents = kind == GigCompensation.Stipend ? input.AmountCents : null;
            gig.PayUnit = kind switch
            {
                GigCompensation.Hourly => "hour",
                GigCompensation.Stipend => Optional(input.PayUnit),
                _ => null,
            };
            gig.HoursPerWeek = input.HoursPerWeek;
            gig.StartsOn = input.StartsOn;
            gig.EndsOn = input.EndsOn;
            gig.Openings = (short)input.Openings;
            gig.RequiredSkillTermIds = [.. (input.Skills ?? []).Distinct()];
            gig.RequiredCourseIds = [.. (input.Courses ?? []).Distinct()];
            gig.IsVirtual = input.IsVirtual;
            gig.NeighbourhoodId = input.IsVirtual ? null : input.NeighbourhoodId;
            gig.ClosesAt = input.ClosesOn is { } last ? EndOf(last) : null;
            if (gig.Status == GigStatuses.Filled && gig.FilledCount < gig.Openings)
            {
                // More openings than offers taken: back on the board.
                gig.Status = GigStatuses.Open;
            }

            gig.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditGigAsync(GigSaved, org, gig.Id, ct).ConfigureAwait(false);
            return Result<Guid>.Success(gig.Id);
        }, cancellationToken);

    /// <summary>
    /// Opens a gig to mentors (from a draft or paused), pauses an open one, or closes one. A gig
    /// opens only while it has an opening left and hasn't passed its closing day.
    /// </summary>
    public Task<Result> SetStatusAsync(OrganisationId org, Guid gigId, string status, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigRecord? gig = await db.Gigs.FirstOrDefaultAsync(g => g.Id == gigId && g.OrgId == org.Value, ct).ConfigureAwait(false);
            if (gig is null)
            {
                return Result.Failure(NoGig());
            }

            bool allowed = (status, gig.Status) switch
            {
                (GigStatuses.Open, GigStatuses.Draft or GigStatuses.Paused) => true,
                (GigStatuses.Paused, GigStatuses.Open) => true,
                (GigStatuses.Closed, not GigStatuses.Closed) => true,
                _ => false,
            };
            if (!allowed)
            {
                return Result.Failure(Error.Conflict("gigs.status", "A draft or paused gig opens, an open one pauses, and any gig closes."));
            }

            if (status == GigStatuses.Open && (gig.FilledCount >= gig.Openings || gig.ClosesAt is { } closes && closes <= clock.StoredNow()))
            {
                return Result.Failure(Error.Conflict("gigs.cannot_open", "A gig opens with an opening left and before its closing day."));
            }

            gig.Status = status;
            gig.UpdatedAt = clock.StoredNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditGigAsync(GigStatusSet, org, gigId, ct, ("status", status)).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>A gig's applications, best match first, each with the match as it stands now. The read is audited.</summary>
    public Task<Result<IReadOnlyList<GigApplicationView>>> ApplicationsAsync(OrganisationId org, Guid gigId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            GigRecord? gig = await db.Gigs.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gigId && g.OrgId == org.Value, ct).ConfigureAwait(false);
            if (gig is null)
            {
                return Result<IReadOnlyList<GigApplicationView>>.Failure(NoGig());
            }

            List<GigApplicationRecord> applications = await db.GigApplications.AsNoTracking()
                .Where(a => a.GigId == gigId && a.State != GigApplicationStates.Withdrawn).ToListAsync(ct).ConfigureAwait(false);
            List<Guid> people = [.. applications.Select(a => a.MentorUserId)];
            Dictionary<Guid, MentorProfileRecord> profiles = await db.MentorProfiles.AsNoTracking().Where(p => people.Contains(p.UserId))
                .ToDictionaryAsync(p => p.UserId, ct).ConfigureAwait(false);
            IReadOnlyDictionary<Guid, string> emails = await identity.GetAdultEmailsAsync(people, ct).ConfigureAwait(false);
            Names names = await NamesAsync([gig], ct).ConfigureAwait(false);

            List<GigApplicationView> views = [];
            foreach (GigApplicationRecord a in applications)
            {
                MentorFacts facts = await FactsAsync(new UserId(a.MentorUserId), [gig], ct).ConfigureAwait(false);
                MentorProfileRecord? p = profiles.GetValueOrDefault(a.MentorUserId);
                views.Add(new GigApplicationView(a.Id, a.GigId, a.MentorUserId, p?.DisplayName ?? "", p?.Headline, emails.GetValueOrDefault(a.MentorUserId),
                    a.CoverNote, a.State, a.AppliedAt, a.DecidedAt, a.DecisionNote, Score(gig, facts, names), a.MatchScore is { } s ? (int)Math.Round(s) : null));
            }

            await audit.RecordInTransactionAsync(db, new AuditAccess
            {
                Action = ApplicationsRead,
                SubjectKind = "mentor_profile",
                SubjectIds = people,
                ActorOrgId = org,
                Detail = new Dictionary<string, string>(StringComparer.Ordinal) { ["gig"] = gigId.ToString() },
            }, ct).ConfigureAwait(false);
            return Result<IReadOnlyList<GigApplicationView>>.Success([.. views
                .OrderBy(v => Array.IndexOf(GigApplicationStates.Live, v.State) is var i and >= 0 ? 0 : 1)
                .ThenByDescending(v => v.Match.Score).ThenBy(v => v.AppliedAt)]);
        }, cancellationToken);

    /// <summary>
    /// Shortlists, offers or rejects an application. An offer needs an opening left; a rejection
    /// can follow an offer the mentor hasn't answered.
    /// </summary>
    public Task<Result> DecideAsync(OrganisationId org, Guid applicationId, string decision, string? note, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            string? text = Optional(note);
            if (text is { Length: > MaxDecisionNote })
            {
                return Result.Failure(Error.Validation("gigs.note", $"A note of up to {MaxDecisionNote} characters."));
            }

            GigApplicationRecord? application = await db.GigApplications.FirstOrDefaultAsync(a => a.Id == applicationId, ct).ConfigureAwait(false);
            GigRecord? gig = application is null ? null
                : await db.Gigs.AsNoTracking().FirstOrDefaultAsync(g => g.Id == application.GigId && g.OrgId == org.Value, ct).ConfigureAwait(false);
            if (application is null || gig is null)
            {
                return Result.Failure(NoApplication());
            }

            string? next = (decision, application.State) switch
            {
                (GigDecisions.Shortlist, GigApplicationStates.Submitted) => GigApplicationStates.Shortlisted,
                (GigDecisions.Offer, GigApplicationStates.Submitted or GigApplicationStates.Shortlisted) => GigApplicationStates.Offered,
                (GigDecisions.Reject, GigApplicationStates.Submitted or GigApplicationStates.Shortlisted or GigApplicationStates.Offered) => GigApplicationStates.Rejected,
                _ => null,
            };
            if (next is null)
            {
                return Result.Failure(Error.Conflict("gigs.decision", "That decision doesn't follow from where the application stands."));
            }

            if (next == GigApplicationStates.Offered && gig.FilledCount >= gig.Openings)
            {
                return Result.Failure(Error.Conflict("gigs.full", "Every opening is taken."));
            }

            application.State = next;
            application.DecidedAt = clock.StoredNow();
            application.DecidedBy = actor.Value;
            application.DecisionNote = text;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditApplicationAsync(Decided, application, org, ct, ("decision", decision)).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    // ---- the mentor's ------------------------------------------------------------------------

    /// <summary>
    /// The open gigs, best match first, each with how this mentor matches and their application if
    /// they've made one: of approved organisations, open, and before their closing day.
    /// </summary>
    public Task<Result<IReadOnlyList<MentorGig>>> BoardAsync(UserId mentor, Guid? skill = null, bool virtualOnly = false, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            Error? refused = await NotMentorAsync(mentor, ct).ConfigureAwait(false);
            if (refused is not null)
            {
                return Result<IReadOnlyList<MentorGig>>.Failure(refused);
            }

            List<GigRecord> gigs = await OpenGigsAsync(ct).ConfigureAwait(false);
            if (skill is { } s)
            {
                gigs = [.. gigs.Where(g => g.RequiredSkillTermIds.Contains(s))];
            }

            if (virtualOnly)
            {
                gigs = [.. gigs.Where(g => g.IsVirtual)];
            }

            List<GigView> views = await ViewsAsync(gigs, ct).ConfigureAwait(false);
            MentorFacts facts = await FactsAsync(mentor, gigs, ct).ConfigureAwait(false);
            Names names = await NamesAsync(gigs, ct).ConfigureAwait(false);
            List<Guid> ids = [.. gigs.Select(g => g.Id)];
            Dictionary<Guid, GigApplicationRecord> mine = await db.GigApplications.AsNoTracking()
                .Where(a => a.MentorUserId == mentor.Value && ids.Contains(a.GigId)).ToDictionaryAsync(a => a.GigId, ct).ConfigureAwait(false);
            return Result<IReadOnlyList<MentorGig>>.Success([.. gigs
                .Select((g, i) => new MentorGig(views[i], Score(g, facts, names), mine.GetValueOrDefault(g.Id)?.Id, mine.GetValueOrDefault(g.Id)?.State))
                .OrderByDescending(m => m.Match.Score).ThenBy(m => m.Gig.ClosesOn ?? DateOnly.MaxValue).ThenBy(m => m.Gig.Id)]);
        }, cancellationToken);

    /// <summary>One gig as this mentor sees it: open, or one they've applied for.</summary>
    public Task<Result<MentorGig>> GigForMentorAsync(UserId mentor, Guid gigId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            Error? refused = await NotMentorAsync(mentor, ct).ConfigureAwait(false);
            if (refused is not null)
            {
                return Result<MentorGig>.Failure(refused);
            }

            GigApplicationRecord? application = await db.GigApplications.AsNoTracking()
                .FirstOrDefaultAsync(a => a.GigId == gigId && a.MentorUserId == mentor.Value, ct).ConfigureAwait(false);
            GigRecord? gig = application is not null
                ? await db.Gigs.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gigId, ct).ConfigureAwait(false)
                : (await OpenGigsAsync(ct).ConfigureAwait(false)).FirstOrDefault(g => g.Id == gigId);
            if (gig is null)
            {
                return Result<MentorGig>.Failure(NoGig());
            }

            GigView view = (await ViewsAsync([gig], ct).ConfigureAwait(false))[0];
            GigMatch match = Score(gig, await FactsAsync(mentor, [gig], ct).ConfigureAwait(false), await NamesAsync([gig], ct).ConfigureAwait(false));
            return Result<MentorGig>.Success(new MentorGig(view, match, application?.Id, application?.State));
        }, cancellationToken);

    /// <summary>
    /// Applies for an open gig with a note, keeping the match as it stands. Applying again is
    /// refused, unless the mentor withdrew: then the application is made afresh.
    /// </summary>
    public Task<Result<Guid>> ApplyAsync(UserId mentor, Guid gigId, string? coverNote, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            Error? refused = await NotMentorAsync(mentor, ct).ConfigureAwait(false);
            if (refused is not null)
            {
                return Result<Guid>.Failure(refused);
            }

            string? note = Optional(coverNote);
            if (note is { Length: > MaxNote })
            {
                return Result<Guid>.Failure(Error.Validation("gigs.cover_note", $"A note of up to {MaxNote} characters."));
            }

            if (!await db.MentorProfiles.AnyAsync(p => p.UserId == mentor.Value, ct).ConfigureAwait(false))
            {
                return Result<Guid>.Failure(Error.Precondition("gigs.no_profile", "Write your mentor profile before you apply: organisations see it with your application."));
            }

            GigRecord? gig = (await OpenGigsAsync(ct).ConfigureAwait(false)).FirstOrDefault(g => g.Id == gigId);
            if (gig is null)
            {
                return Result<Guid>.Failure(Error.NotFound("gigs.not_open", "That gig isn't open for applications."));
            }

            GigMatch match = Score(gig, await FactsAsync(mentor, [gig], ct).ConfigureAwait(false), await NamesAsync([gig], ct).ConfigureAwait(false));
            GigApplicationRecord? application = await db.GigApplications.FirstOrDefaultAsync(a => a.GigId == gigId && a.MentorUserId == mentor.Value, ct).ConfigureAwait(false);
            DateTimeOffset now = clock.StoredNow();
            if (application is not null && application.State != GigApplicationStates.Withdrawn)
            {
                return Result<Guid>.Failure(Error.Conflict("gigs.already_applied", "You've applied for this gig already."));
            }

            if (application is null)
            {
                application = new GigApplicationRecord
                {
                    Id = UuidV7.NewId(),
                    TenantId = tenant.TenantId.Value,
                    GigId = gigId,
                    MentorUserId = mentor.Value,
                    State = GigApplicationStates.Submitted,
                };
                db.GigApplications.Add(application);
            }

            application.State = GigApplicationStates.Submitted;
            application.CoverNote = note;
            application.MatchScore = match.Score;
            application.MatchExplanation = JsonSerializer.Serialize(match.Explanation, Json);
            application.AppliedAt = now;
            application.DecidedAt = null;
            application.DecidedBy = null;
            application.DecisionNote = null;
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return Result<Guid>.Failure(Error.Conflict("gigs.already_applied", "You've applied for this gig already."));
            }

            await AuditApplicationAsync(Applied, application, new OrganisationId(gig.OrgId), ct, ("score", match.Score.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            return Result<Guid>.Success(application.Id);
        }, cancellationToken);

    /// <summary>The mentor's applications, newest first.</summary>
    public Task<IReadOnlyList<MyGigApplication>> MineAsync(UserId mentor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<MyGigApplication>>(async ct =>
        {
            List<GigApplicationRecord> applications = await db.GigApplications.AsNoTracking().Where(a => a.MentorUserId == mentor.Value)
                .OrderByDescending(a => a.AppliedAt).ThenBy(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
            List<Guid> ids = [.. applications.Select(a => a.GigId).Distinct()];
            List<GigRecord> gigs = await db.Gigs.AsNoTracking().Where(g => ids.Contains(g.Id)).ToListAsync(ct).ConfigureAwait(false);
            Dictionary<Guid, GigView> views = (await ViewsAsync(gigs, ct).ConfigureAwait(false)).ToDictionary(v => v.Id);
            return [.. applications.Where(a => views.ContainsKey(a.GigId)).Select(a => new MyGigApplication(a.Id, views[a.GigId], a.State, a.AppliedAt, a.DecisionNote))];
        }, cancellationToken);

    /// <summary>Withdraws an application that's still to be settled, an unanswered offer included.</summary>
    public Task<Result> WithdrawAsync(UserId mentor, Guid applicationId, CancellationToken cancellationToken = default) =>
        AnswerAsync(mentor, applicationId, GigApplicationStates.Live, GigApplicationStates.Withdrawn, Withdrew, cancellationToken);

    /// <summary>Declines an offer.</summary>
    public Task<Result> DeclineAsync(UserId mentor, Guid applicationId, CancellationToken cancellationToken = default) =>
        AnswerAsync(mentor, applicationId, [GigApplicationStates.Offered], GigApplicationStates.Declined, OfferDeclined, cancellationToken);

    /// <summary>Accepts an offer, taking one of the gig's openings; the last one fills the gig.</summary>
    public Task<Result> AcceptAsync(UserId mentor, Guid applicationId, CancellationToken cancellationToken = default) =>
        AnswerAsync(mentor, applicationId, [GigApplicationStates.Offered], GigApplicationStates.Accepted, OfferAccepted, cancellationToken);

    /// <summary>
    /// How a mentor matches a gig now, whatever its state: what an assignment's gates are judged by
    /// (D132). <see cref="GigMatch.Ready"/> when they hold.
    /// </summary>
    internal async Task<GigMatch> MatchNowAsync(UserId mentor, GigRecord gig, CancellationToken ct) =>
        Score(gig, await FactsAsync(mentor, [gig], ct).ConfigureAwait(false), await NamesAsync([gig], ct).ConfigureAwait(false));

    // ---- helpers -----------------------------------------------------------------------------

    private Task<Result> AnswerAsync(UserId mentor, Guid applicationId, string[] from, string to, string action, CancellationToken cancellationToken) =>
        db.InTransactionAsync(async ct =>
        {
            GigApplicationRecord? application = await db.GigApplications
                .FirstOrDefaultAsync(a => a.Id == applicationId && a.MentorUserId == mentor.Value, ct).ConfigureAwait(false);
            if (application is null)
            {
                return Result.Failure(NoApplication());
            }

            if (!from.Contains(application.State, StringComparer.Ordinal))
            {
                return Result.Failure(Error.Conflict("gigs.answer", "That doesn't follow from where the application stands."));
            }

            Guid gigId = application.GigId;
            if (to == GigApplicationStates.Accepted)
            {
                // One statement, so two acceptances can't take the same last opening.
                int taken = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"update workforce.gig set filled_count = filled_count + 1, status = case when filled_count + 1 = openings then 'filled' else status end, updated_at = now() where id = {gigId} and filled_count < openings",
                    ct).ConfigureAwait(false);
                if (taken == 0)
                {
                    return Result.Failure(Error.Conflict("gigs.full", "Every opening is taken."));
                }
            }

            application.State = to;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            Guid org = await db.Gigs.Where(g => g.Id == gigId).Select(g => g.OrgId).FirstAsync(ct).ConfigureAwait(false);
            await AuditApplicationAsync(action, application, new OrganisationId(org), ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    private async Task<Error?> NotMentorAsync(UserId user, CancellationToken ct)
    {
        if (await identity.IsMinorAsync(user, ct).ConfigureAwait(false))
        {
            return Error.Forbidden("gigs.adults_only", "Gigs are for adult mentors.");
        }

        return (await directory.GetMembershipsAsync(user, ct).ConfigureAwait(false)).Any(m => m.OrgRole == Mentors.Mentors.MentorRole)
            ? null
            : Error.Forbidden("gigs.not_mentor", "Gigs are for people an organisation has made a mentor.");
    }

    private async Task<List<GigRecord>> OpenGigsAsync(CancellationToken ct)
    {
        DateTimeOffset now = clock.StoredNow();
        List<GigRecord> open = await db.Gigs.AsNoTracking()
            .Where(g => g.Status == GigStatuses.Open && (g.ClosesAt == null || g.ClosesAt > now))
            .OrderByDescending(g => g.CreatedAt).Take(500).ToListAsync(ct).ConfigureAwait(false);
        List<GigRecord> approved = [];
        Dictionary<Guid, bool> orgs = [];
        foreach (GigRecord g in open)
        {
            if (!orgs.TryGetValue(g.OrgId, out bool ok))
            {
                ok = orgs[g.OrgId] = await directory.GetStatusAsync(new OrganisationId(g.OrgId), ct).ConfigureAwait(false) == OrganisationStatus.Approved;
            }

            if (ok)
            {
                approved.Add(g);
            }
        }

        return approved;
    }

    private async Task<Error?> CheckAsync(GigInput input, int filled, CancellationToken ct)
    {
        string? title = Optional(input.Title);
        string? description = Optional(input.Description);
        if (title is null or { Length: > MaxTitle } || description is null or { Length: > MaxDescription })
        {
            return Error.Validation("gigs.text", $"A title of up to {MaxTitle} characters, and a description of up to {MaxDescription}.");
        }

        string? kind = Optional(input.CompensationKind);
        if (kind is null || !GigCompensation.All.Contains(kind, StringComparer.Ordinal))
        {
            return Error.Validation("gigs.compensation", "Choose how the gig pays.");
        }

        bool paid = kind is GigCompensation.Hourly or GigCompensation.Stipend;
        if (paid && input.AmountCents is null or < 1 or > 100000000)
        {
            return Error.Validation("gigs.amount", "Say what the gig pays.");
        }

        if (kind == GigCompensation.Stipend && Optional(input.PayUnit) is { } unit && !GigCompensation.StipendUnits.Contains(unit, StringComparer.Ordinal))
        {
            return Error.Validation("gigs.pay_unit", "Choose what the stipend is paid per.");
        }

        if (input.HoursPerWeek is < 0.5m or > 60m)
        {
            return Error.Validation("gigs.hours", "From half an hour to 60 hours a week, or say nothing.");
        }

        if (input.StartsOn is { } s && input.EndsOn is { } e && e < s)
        {
            return Error.Validation("gigs.dates", "A gig ends on or after the day it starts.");
        }

        if (input.Openings is < 1 or > MaxOpenings || input.Openings < filled)
        {
            return Error.Validation("gigs.openings", $"From 1 to {MaxOpenings} openings, and no fewer than the offers already accepted.");
        }

        List<Guid> skills = [.. (input.Skills ?? []).Distinct()];
        List<Guid> courses = [.. (input.Courses ?? []).Distinct()];
        if (skills.Count > MaxSkills || courses.Count > MaxCourses)
        {
            return Error.Validation("gigs.too_many", $"Up to {MaxSkills} skills and {MaxCourses} courses.");
        }

        if (skills.Count > 0)
        {
            IReadOnlyList<TermSummary> known = await taxonomy.GetTermsAsync(skills, tenant.Locale.Code, ct).ConfigureAwait(false);
            if (skills.Any(x => !known.Any(k => k.Id == x && k.Vocabulary == MentorVocabularies.Skill)))
            {
                return Error.Validation("gigs.skills", "Choose skills from the county's list.");
            }
        }

        if (courses.Count > 0 && (await training.PublishedAsync(courses, ct).ConfigureAwait(false)).Count != courses.Count)
        {
            return Error.Validation("gigs.courses", "Choose courses from the county's published training.");
        }

        if (!input.IsVirtual && input.NeighbourhoodId is { } hood
            && !(await geography.GetNeighbourhoodNamesAsync([hood], tenant.Locale.Code, ct).ConfigureAwait(false)).ContainsKey(hood))
        {
            return Error.Validation("gigs.neighbourhood", "Choose one of the county's neighbourhoods, or none.");
        }

        if (input.ClosesOn is { } closes && closes < clock.TodayIn(tenant.TimeZone))
        {
            return Error.Validation("gigs.closes", "The closing day is today or later.");
        }

        return null;
    }

    /// <summary>What a match needs to know about a mentor, against the gigs given.</summary>
    private sealed record MentorFacts(
        IReadOnlySet<Guid> Skills,
        bool HasFreeTimes,
        int? WeeklyHours,
        Guid? Neighbourhood,
        bool WillingVirtual,
        IReadOnlySet<Guid> HeldCourses,
        IReadOnlyList<CourseRef> CountyCourses,
        IReadOnlySet<Guid> CountyCurrent,
        IReadOnlySet<Guid> ClearedAt);

    private async Task<MentorFacts> FactsAsync(UserId mentor, IReadOnlyList<GigRecord> gigs, CancellationToken ct)
    {
        MentorProfileRecord? p = await db.MentorProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == mentor.Value, ct).ConfigureAwait(false);
        bool free = await db.MentorAvailability.AnyAsync(a => a.MentorUserId == mentor.Value, ct).ConfigureAwait(false);
        IReadOnlySet<Guid> held = await training.HeldAsync(mentor, [.. gigs.SelectMany(g => g.RequiredCourseIds).Distinct()], ct).ConfigureAwait(false);
        TrainingStatus status = await training.StatusAsync(mentor, ct).ConfigureAwait(false);
        List<RequiredCourse> county = [.. status.Required.Where(r => r.IsBlocking && r.AppliesTo.Contains(TrainingRoles.Mentor, StringComparer.Ordinal))];
        // Cleared for a gig means as its own organisation would judge it: its own record of them, or
        // a county-wide one (D132, as the clearance gate judges staff). Another organisation's
        // record of them doesn't count.
        HashSet<Guid> clearedAt = [];
        foreach (Guid org in gigs.Select(g => g.OrgId).Distinct())
        {
            if ((await clearances.ClearedAsync([(mentor.Value, org)], ct).ConfigureAwait(false)).Contains(mentor.Value))
            {
                clearedAt.Add(org);
            }
        }

        return new MentorFacts(
            new HashSet<Guid>(p?.SkillTermIds ?? []), free, p?.WeeklyHoursSought, p?.HomeNeighbourhoodId, p?.WillingVirtual ?? false, held,
            [.. county.Select(r => new CourseRef(r.CourseId, r.Slug, r.Title))], new HashSet<Guid>(county.Where(r => r.Current).Select(r => r.CourseId)), clearedAt);
    }

    /// <summary>The names a match explains itself with: skills and courses, in the reader's language.</summary>
    private sealed record Names(IReadOnlyDictionary<Guid, string> Skills, IReadOnlyDictionary<Guid, string> Courses);

    private async Task<Names> NamesAsync(IReadOnlyList<GigRecord> gigs, CancellationToken ct)
    {
        List<Guid> skills = [.. gigs.SelectMany(g => g.RequiredSkillTermIds).Distinct()];
        Dictionary<Guid, string> skillNames = skills.Count == 0 ? [] : (await taxonomy.GetTermsAsync(skills, tenant.Locale.Code, ct).ConfigureAwait(false))
            .ToDictionary(t => t.Id, t => t.Name ?? t.Code);
        Dictionary<Guid, string> courseNames = (await training.PublishedAsync([.. gigs.SelectMany(g => g.RequiredCourseIds).Distinct()], ct).ConfigureAwait(false))
            .ToDictionary(c => c.Id, c => c.Title);
        return new Names(skillNames, courseNames);
    }

    /// <summary>The match, out of 100: skills 40, schedule 20 (free times 10, hours 10), place 20, training 20.</summary>
    private static GigMatch Score(GigRecord gig, MentorFacts m, Names names)
    {
        List<Guid> wanted = [.. gig.RequiredSkillTermIds.Where(names.Skills.ContainsKey)];
        List<Guid> matched = [.. wanted.Where(m.Skills.Contains)];
        int skills = wanted.Count == 0 ? 40 : (int)Math.Round(40.0 * matched.Count / wanted.Count);

        bool hoursFit = gig.HoursPerWeek is not { } hours || m.WeeklyHours is not { } sought || hours <= sought;
        int schedule = (m.HasFreeTimes ? 10 : 0) + (hoursFit ? 10 : 0);

        string place = gig.IsVirtual
            ? m.WillingVirtual ? "online" : "not_online"
            : gig.NeighbourhoodId is null || m.Neighbourhood is null ? "unknown"
            : gig.NeighbourhoodId == m.Neighbourhood ? "same_neighbourhood" : "elsewhere";
        int where = place switch { "online" or "same_neighbourhood" => 20, "unknown" => 10, "elsewhere" => 5, _ => 0 };

        // The gig's courses, and the county's blocking courses for mentors; the county's count while in their grace.
        List<CourseRef> required = [.. gig.RequiredCourseIds.Where(names.Courses.ContainsKey).Select(c => new CourseRef(c, "", names.Courses[c]))];
        required.AddRange(m.CountyCourses.Where(c => required.All(r => r.Id != c.Id)));
        List<CourseRef> missing = [.. required.Where(c => !m.HeldCourses.Contains(c.Id) && !m.CountyCurrent.Contains(c.Id))];
        int trained = required.Count == 0 ? 20 : (int)Math.Round(20.0 * (required.Count - missing.Count) / required.Count);

        MatchExplanation why = new(
            [new MatchFactor("skills", skills, 40), new MatchFactor("schedule", schedule, 20), new MatchFactor("place", where, 20), new MatchFactor("training", trained, 20)],
            [.. matched.Select(s => names.Skills[s])],
            [.. wanted.Where(s => !m.Skills.Contains(s)).Select(s => names.Skills[s])],
            [.. missing.Select(c => c.Title)],
            m.ClearedAt.Contains(gig.OrgId),
            m.HasFreeTimes,
            hoursFit,
            place);
        return new GigMatch(skills + schedule + where + trained, why);
    }

    private async Task<List<GigView>> ViewsAsync(List<GigRecord> gigs, CancellationToken ct)
    {
        if (gigs.Count == 0)
        {
            return [];
        }

        Names names = await NamesAsync(gigs, ct).ConfigureAwait(false);
        Dictionary<Guid, string> skillCodes = [];
        List<Guid> skills = [.. gigs.SelectMany(g => g.RequiredSkillTermIds).Distinct()];
        if (skills.Count > 0)
        {
            skillCodes = (await taxonomy.GetTermsAsync(skills, tenant.Locale.Code, ct).ConfigureAwait(false)).ToDictionary(t => t.Id, t => t.Code);
        }

        Dictionary<Guid, CourseRef> courses = (await training.PublishedAsync([.. gigs.SelectMany(g => g.RequiredCourseIds).Distinct()], ct).ConfigureAwait(false))
            .ToDictionary(c => c.Id);
        IReadOnlyDictionary<Guid, string> hoods = await geography.GetNeighbourhoodNamesAsync(
            [.. gigs.Where(g => g.NeighbourhoodId is not null).Select(g => g.NeighbourhoodId!.Value).Distinct()], tenant.Locale.Code, ct).ConfigureAwait(false);
        Dictionary<Guid, string> orgs = [];
        foreach (Guid org in gigs.Select(g => g.OrgId).Distinct())
        {
            orgs[org] = await directory.GetOrganisationNameAsync(new OrganisationId(org), ct).ConfigureAwait(false) ?? "";
        }

        DateTimeOffset now = clock.StoredNow();
        return [.. gigs.Select(g => new GigView(
            g.Id, g.OrgId, orgs[g.OrgId], g.Title, g.Description, g.CompensationKind,
            g.PayRateCents ?? g.StipendCents, g.PayUnit, g.HoursPerWeek, g.StartsOn, g.EndsOn, g.Openings, g.FilledCount,
            [.. g.RequiredSkillTermIds.Where(names.Skills.ContainsKey).Select(s => new MentorTerm(s, skillCodes.GetValueOrDefault(s, ""), names.Skills[s]))],
            [.. g.RequiredCourseIds.Where(courses.ContainsKey).Select(c => courses[c])],
            g.IsVirtual, g.NeighbourhoodId, g.NeighbourhoodId is { } h ? hoods.GetValueOrDefault(h) : null,
            g.Status, ClosesOn(g), g.Status == GigStatuses.Open && (g.ClosesAt is null || g.ClosesAt > now)))];
    }

    /// <summary>The first moment after the closing day, in the county's time.</summary>
    private DateTimeOffset EndOf(DateOnly day)
    {
        DateTime local = day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, tenant.TimeZone), TimeSpan.Zero);
    }

    private DateOnly? ClosesOn(GigRecord g) =>
        g.ClosesAt is { } at ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, tenant.TimeZone).DateTime).AddDays(-1) : null;

    private Task AuditGigAsync(string action, OrganisationId org, Guid gigId, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "gig",
            SubjectIds = [gigId],
            ActorOrgId = org,
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private Task AuditApplicationAsync(string action, GigApplicationRecord application, OrganisationId org, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "gig_application",
            SubjectIds = [application.Id],
            ActorOrgId = org,
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static string? Optional(string? text) => text?.Trim() is { Length: > 0 } t ? t : null;

    private static Error NoGig() => Error.NotFound("gigs.no_gig", "There's no such gig.");

    private static Error NoApplication() => Error.NotFound("gigs.no_application", "There's no such application.");
}

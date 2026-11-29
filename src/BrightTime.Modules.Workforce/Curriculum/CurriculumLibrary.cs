using System.Globalization;
using System.Text.RegularExpressions;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Workforce.Curriculum;

/// <summary>A session as its authors write it (D134): what it's for, the plan, and how long it takes.</summary>
public sealed record CurriculumSessionInput(string? Title, string? Objectives, string? Plan, int? Minutes);

/// <summary>
/// A resource as its authors write it (D134): a labelled https link, for the whole curriculum
/// (<see cref="Session"/> null) or for one session, by its number in the sessions written.
/// </summary>
public sealed record CurriculumResourceInput(string? Label, string? Link, string? Kind, int? Session);

/// <summary>
/// A curriculum as its authors write it (D134). <see cref="Sessions"/> and <see cref="Resources"/>
/// replace what's there, in order; null leaves them as they are.
/// </summary>
public sealed record CurriculumInput(
    string? Slug,
    string? Title,
    string? Summary,
    int? AgeMin,
    int? AgeMax,
    string? Licence,
    IReadOnlyList<CurriculumSessionInput>? Sessions,
    IReadOnlyList<CurriculumResourceInput>? Resources);

/// <summary>One session of a curriculum, in order.</summary>
public sealed record CurriculumSessionView(Guid Id, int Order, string Title, string? Objectives, string? Plan, int? Minutes);

/// <summary>One resource: a link, for the whole curriculum (<see cref="SessionId"/> null) or one session.</summary>
public sealed record CurriculumResourceView(Guid Id, string Label, string Link, string Kind, Guid? SessionId);

/// <summary>
/// A curriculum with its sessions and resources (D134). <see cref="AuthorOrgId"/> null is the
/// county's own; <see cref="ReviewNote"/> is the organiser's last word on it.
/// </summary>
public sealed record CurriculumView(
    Guid Id,
    string Slug,
    string Title,
    string? Summary,
    int? AgeMin,
    int? AgeMax,
    string Licence,
    Guid? AuthorOrgId,
    string? AuthorName,
    string ReviewState,
    string? ReviewNote,
    string Status,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? ReviewedAt,
    DateTimeOffset? PublishedAt,
    decimal? TotalHours,
    int Adoptions,
    IReadOnlyList<CurriculumSessionView> Sessions,
    IReadOnlyList<CurriculumResourceView> Resources);

/// <summary>A curriculum in a list: who wrote it, where it stands, its sessions, and how many organisations use it.</summary>
public sealed record CurriculumRow(
    Guid Id,
    string Slug,
    string Title,
    string? Summary,
    int? AgeMin,
    int? AgeMax,
    Guid? AuthorOrgId,
    string? AuthorName,
    string ReviewState,
    string Status,
    DateTimeOffset? SubmittedAt,
    int Sessions,
    decimal? TotalHours,
    int Adoptions);

/// <summary>An organisation's use of a curriculum, perhaps for one of its listings.</summary>
public sealed record AdoptionView(
    Guid Id,
    Guid CurriculumId,
    string Slug,
    string Title,
    string Status,
    Guid? ListingId,
    string? ListingTitle,
    string? Note,
    DateTimeOffset AdoptedAt);

/// <summary>A vetted curriculum a listing follows, for its public page: its title and who wrote it (null: the county).</summary>
public sealed record ListingCurriculum(string Title, string? AuthorName);

/// <summary>
/// The curriculum library (M6, D134). An organisation's admins write a curriculum session by
/// session, with links to its resources, and submit it to the county; the county's organisers vet
/// it, which puts it in the library, or send it back with a note, or reject it. The county writes
/// its own the same way. A vetted curriculum's content is fixed, since organisations adopt what was
/// vetted; archiving takes it out of the library.
/// </summary>
/// <remarks>
/// <para>
/// The library is read by adults who hold a role at an organisation (staff, admins, mentors), and by
/// the county's organisers. Programme staff and admins adopt a vetted curriculum for their
/// organisation, or for one of its listings, whose public page then says it follows it.
/// </para>
/// <para>
/// The caller checks the permissions: <c>curriculum.submit</c> for an organisation's authors,
/// <c>curriculum.adopt</c> for adopting, <c>curriculum.vet</c> for the county's organisers. An
/// <see cref="OrganisationId"/> of null means the county: writing its own, or, for archiving and
/// reading, any curriculum. Nothing here is a young person's record.
/// </para>
/// </remarks>
public sealed partial class CurriculumLibrary(
    WorkforceDbContext db,
    ITenantContext tenant,
    AuditTrail audit,
    IClock clock,
    IDirectoryQueries directory,
    IIdentityQueries identity,
    IListingDetails listings)
{
    public const string Saved = "workforce.curriculum.saved";
    public const string Submitted = "workforce.curriculum.submitted";
    public const string Deleted = "workforce.curriculum.deleted";
    public const string Vetted = "workforce.curriculum.vetted";
    public const string ChangesRequested = "workforce.curriculum.changes_requested";
    public const string Rejected = "workforce.curriculum.rejected";
    public const string Archived = "workforce.curriculum.archived";
    public const string Adopted = "workforce.curriculum.adopted";
    public const string Unadopted = "workforce.curriculum.unadopted";

    /// <summary>Notification kind for an organiser's decision (<c>ck_notification_kind</c>).</summary>
    public const string NoticeKind = "curriculum_decision";

    /// <summary>Notification kind for a curriculum waiting for the county (D136).</summary>
    public const string SubmittedKind = "curriculum_submitted";

    /// <summary>Who vets curricula (plan/04): Identity holds the permission's name.</summary>
    public const string VetPermission = "curriculum.vet";

    public const int MaxTitle = 120;
    public const int MaxSummary = 2000;
    public const int MaxObjectives = 4000;
    public const int MaxPlan = 20000;
    public const int MaxSessions = 20;
    public const int MaxResources = 20;
    public const int MaxLabel = 120;
    public const int MaxLink = 2000;
    public const int MaxNote = 2000;
    public const int MaxAdoptionNote = 1000;
    public const int MinAge = 3;
    public const int MaxAge = 25;

    // ---- authors: an organisation's admins, or the county ------------------------------------

    /// <summary>The curricula an organisation wrote (or, with null, the county), newest first.</summary>
    public Task<IReadOnlyList<CurriculumRow>> WrittenByAsync(OrganisationId? author, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            Guid? org = author?.Value;
            List<CurriculumRecord> rows = await db.Curricula.AsNoTracking().Where(c => c.AuthorOrgId == org)
                .OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
            return await RowsAsync(rows, ct).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>One curriculum, in any state: an organisation's own, or, with null, any (for the county's organisers).</summary>
    public Task<CurriculumView?> GetAsync(OrganisationId? author, Guid curriculumId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            CurriculumRecord? c = await db.Curricula.AsNoTracking().FirstOrDefaultAsync(x => x.Id == curriculumId, ct).ConfigureAwait(false);
            return c is null || (author is { } org && c.AuthorOrgId != org.Value) ? null : await ViewAsync(c, ct).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// Writes a new curriculum as a draft, or changes one that's a draft or was sent back. One
    /// waiting for the county, or vetted, or rejected, stays as it is.
    /// </summary>
    public Task<Result<Guid>> SaveAsync(OrganisationId? author, Guid? curriculumId, CurriculumInput input, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(input);
            string? title = Optional(input.Title);
            string? summary = Optional(input.Summary);
            if (title is null or { Length: > MaxTitle } || summary is { Length: > MaxSummary })
            {
                return Result<Guid>.Failure(Error.Validation("curriculum.text", $"A title of up to {MaxTitle} characters, and a summary of up to {MaxSummary}."));
            }

            if (input.AgeMin is { } low && (low < MinAge || low > MaxAge) || input.AgeMax is { } high && (high < MinAge || high > MaxAge)
                || input.AgeMin > input.AgeMax)
            {
                return Result<Guid>.Failure(Error.Validation("curriculum.ages", $"Ages from {MinAge} to {MaxAge}, the youngest no older than the oldest."));
            }

            string licence = Optional(input.Licence) ?? CurriculumLicences.Default;
            if (!CurriculumLicences.All.Contains(licence, StringComparer.Ordinal))
            {
                return Result<Guid>.Failure(Error.Validation("curriculum.licence", "Choose one of the licences offered."));
            }

            CurriculumRecord? c = null;
            if (curriculumId is { } id)
            {
                c = await OwnAsync(author, id, ct).ConfigureAwait(false);
                if (c is null)
                {
                    return Result<Guid>.Failure(NoCurriculum());
                }

                if (Unchangeable(c) is { } fixedNow)
                {
                    return Result<Guid>.Failure(fixedNow);
                }
            }

            string slug = Optional(input.Slug)?.ToLowerInvariant() ?? c?.Slug ?? "";
            if (!SlugOk(slug))
            {
                return Result<Guid>.Failure(Error.Validation("curriculum.slug", "Give the curriculum an address of 3 to 60 lower-case letters, digits and hyphens."));
            }

            Guid self = c?.Id ?? Guid.Empty;
            if (await db.Curricula.AnyAsync(x => x.Slug == slug && x.Id != self, ct).ConfigureAwait(false))
            {
                return Result<Guid>.Failure(Error.Conflict("curriculum.slug_taken", "Another curriculum has that address."));
            }

            List<CurriculumSessionInput>? sessions = input.Sessions is null ? null : [.. input.Sessions.Where(s => !IsBlank(s))];
            List<CurriculumResourceInput>? resources = input.Resources is null ? null : [.. input.Resources.Where(r => !IsBlank(r))];
            if (sessions is not null && CheckSessions(sessions) is { } sessionProblem)
            {
                return Result<Guid>.Failure(sessionProblem);
            }

            int sessionCount = sessions?.Count ?? (c is null ? 0 : c.SessionCount);
            if (resources is not null && CheckResources(resources, sessionCount) is { } resourceProblem)
            {
                return Result<Guid>.Failure(resourceProblem);
            }

            DateTimeOffset now = clock.StoredNow();
            if (c is null)
            {
                c = new CurriculumRecord
                {
                    Id = UuidV7.NewId(),
                    TenantId = tenant.TenantId.Value,
                    AuthorOrgId = author?.Value,
                    ReviewState = CurriculumReviewStates.Draft,
                    Status = CurriculumStatuses.Draft,
                    CreatedBy = actor.Value,
                    CreatedAt = now,
                };
                db.Curricula.Add(c);
            }

            c.Slug = slug;
            c.Title = title;
            c.Summary = summary;
            c.AgeMin = (short?)input.AgeMin;
            c.AgeMax = (short?)input.AgeMax;
            c.Licence = licence;
            c.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            Guid cid = c.Id;
            List<Guid>? sessionIds = null;
            if (sessions is not null)
            {
                // Resources point at sessions: both go, and the sessions come back first.
                await db.CurriculumResources.Where(r => r.CurriculumId == cid).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.CurriculumSessions.Where(s => s.CurriculumId == cid).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                List<CurriculumSessionRecord> made = [.. sessions.Select((s, i) => new CurriculumSessionRecord
                {
                    Id = UuidV7.NewId(),
                    CurriculumId = cid,
                    SortOrder = (short)(i + 1),
                    Title = s.Title!.Trim(),
                    ObjectivesMd = Optional(s.Objectives),
                    PlanMd = Optional(s.Plan),
                    Minutes = (short?)s.Minutes,
                })];
                db.CurriculumSessions.AddRange(made);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                sessionIds = [.. made.Select(s => s.Id)];
                c.SessionCount = (short)made.Count;
                int known = made.Where(s => s.Minutes is not null).Sum(s => (int)s.Minutes!.Value);
                c.TotalHours = made.Any(s => s.Minutes is not null) ? Math.Round(known / 60m, 2) : null;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                resources ??= [];
            }

            if (resources is not null)
            {
                sessionIds ??= await db.CurriculumSessions.AsNoTracking().Where(s => s.CurriculumId == cid).OrderBy(s => s.SortOrder)
                    .Select(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
                if (input.Sessions is null)
                {
                    await db.CurriculumResources.Where(r => r.CurriculumId == cid).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                }

                List<Guid> order = sessionIds;
                db.CurriculumResources.AddRange(resources.Select((r, i) => new CurriculumResourceRecord
                {
                    Id = UuidV7.NewId(),
                    CurriculumId = cid,
                    SessionId = r.Session is { } n ? order[n - 1] : null,
                    SortOrder = (short)(i + 1),
                    Label = r.Label!.Trim(),
                    ExternalUrl = Optional(r.Link),
                    ResourceKind = Optional(r.Kind) ?? CurriculumResourceKinds.Handout,
                }));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            await AuditAsync(Saved, cid, ct, ("sessions", sessions?.Count.ToString(CultureInfo.InvariantCulture) ?? "kept"),
                ("resources", resources?.Count.ToString(CultureInfo.InvariantCulture) ?? "kept")).ConfigureAwait(false);
            return Result<Guid>.Success(cid);
        }, cancellationToken);

    /// <summary>Sends a draft, or one sent back, to the county. It needs a summary and a session, and is fixed while it waits.</summary>
    public Task<Result> SubmitAsync(OrganisationId? author, Guid curriculumId, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            CurriculumRecord? c = await OwnAsync(author, curriculumId, ct).ConfigureAwait(false);
            if (c is null)
            {
                return Result.Failure(NoCurriculum());
            }

            if (Unchangeable(c) is { } refused)
            {
                return Result.Failure(refused);
            }

            if (c.Summary is null || c.SessionCount == 0)
            {
                return Result.Failure(Error.Validation("curriculum.incomplete", "Write a summary and at least one session before you submit it."));
            }

            DateTimeOffset now = clock.StoredNow();
            c.ReviewState = CurriculumReviewStates.Submitted;
            c.SubmittedAt = now;
            c.SubmittedBy = actor.Value;
            c.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Submitted, c.Id, ct).ConfigureAwait(false);

            // The county's organisers hear at once (D136), but not one who sent it or belongs to the organisation that wrote it.
            IReadOnlyList<OrganisationMembership> members = c.AuthorOrgId is { } org
                ? await directory.GetOrganisationMembersAsync(new OrganisationId(org), ct).ConfigureAwait(false)
                : [];
            Dictionary<string, string> words = new(StringComparer.Ordinal)
            {
                ["title"] = c.Title,
                ["author"] = c.AuthorOrgId is { } by ? await directory.GetOrganisationNameAsync(new OrganisationId(by), ct).ConfigureAwait(false) ?? "" : "",
            };
            string key = c.AuthorOrgId is null ? "notify.curriculum.submitted_county" : "notify.curriculum.submitted";
            foreach (Guid organiser in await identity.GetUsersWithPermissionAsync(VetPermission, ct).ConfigureAwait(false))
            {
                if (organiser == actor.Value || members.Any(m => m.UserId.Value == organiser))
                {
                    continue;
                }

                await db.PublishAsync(tenant.TenantId, new NotificationRequested(organiser, SubmittedKind, key, words, $"/organiser/curriculum/{c.Id:D}",
                    $"curriculum.submitted:{c.Id:N}:{organiser:N}:{now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}"), ct).ConfigureAwait(false);
            }

            return Result.Success();
        }, cancellationToken);

    /// <summary>Deletes a curriculum that was never vetted, and isn't waiting for the county.</summary>
    public Task<Result> DeleteAsync(OrganisationId? author, Guid curriculumId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            CurriculumRecord? c = await OwnAsync(author, curriculumId, ct).ConfigureAwait(false);
            if (c is null)
            {
                return Result.Failure(NoCurriculum());
            }

            if (c.Status != CurriculumStatuses.Draft)
            {
                return Result.Failure(Fixed());
            }

            if (c.ReviewState is CurriculumReviewStates.Submitted or CurriculumReviewStates.InReview)
            {
                return Result.Failure(UnderReview());
            }

            await AuditAsync(Deleted, c.Id, ct, ("title", c.Title)).ConfigureAwait(false);
            db.Curricula.Remove(c);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>
    /// Takes a vetted curriculum out of the library: an organisation its own, or, with null, the
    /// county's organisers any. Adoptions stay on record; listings stop showing it.
    /// </summary>
    public Task<Result> ArchiveAsync(OrganisationId? author, Guid curriculumId, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            CurriculumRecord? c = await db.Curricula.FirstOrDefaultAsync(x => x.Id == curriculumId, ct).ConfigureAwait(false);
            if (c is null || (author is { } org && c.AuthorOrgId != org.Value))
            {
                return Result.Failure(NoCurriculum());
            }

            if (c.Status != CurriculumStatuses.Published)
            {
                return Result.Failure(Error.Conflict("curriculum.not_published", "Only a curriculum in the library is archived."));
            }

            c.Status = CurriculumStatuses.Archived;
            c.UpdatedAt = clock.StoredNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Archived, c.Id, ct, ("by", author is null ? "county" : "author")).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    // ---- the county's organisers -------------------------------------------------------------

    /// <summary>
    /// Every curriculum but other organisations' drafts: those waiting for a decision first, the
    /// longest waiting first, then the rest, most recently changed first.
    /// </summary>
    public Task<IReadOnlyList<CurriculumRow>> ForCountyAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            List<CurriculumRecord> rows = await db.Curricula.AsNoTracking()
                .Where(c => c.AuthorOrgId == null || c.ReviewState != CurriculumReviewStates.Draft)
                .ToListAsync(ct).ConfigureAwait(false);
            List<CurriculumRecord> ordered =
            [
                .. rows.Where(Waiting).OrderBy(c => c.SubmittedAt).ThenBy(c => c.Id),
                .. rows.Where(c => !Waiting(c)).OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.Id),
            ];
            return await RowsAsync(ordered, ct).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// An organiser's decision on a submitted curriculum: vetted (it's published), changes asked
    /// for, or rejected, the last two with a note its authors read. No one decides on a curriculum
    /// from an organisation they belong to. The submitter is told.
    /// </summary>
    public Task<Result> DecideAsync(Guid curriculumId, string decision, string? note, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            if (!CurriculumDecisions.All.Contains(decision, StringComparer.Ordinal))
            {
                return Result.Failure(Error.Validation("curriculum.decision", "Vet it, ask for changes, or reject it."));
            }

            string? why = Optional(note);
            if (why is { Length: > MaxNote } || (why is null && decision != CurriculumDecisions.Vet))
            {
                return Result.Failure(Error.Validation("curriculum.note", $"Say why, in up to {MaxNote} characters: its authors read it."));
            }

            CurriculumRecord? c = await db.Curricula.FirstOrDefaultAsync(x => x.Id == curriculumId, ct).ConfigureAwait(false);
            if (c is null)
            {
                return Result.Failure(NoCurriculum());
            }

            if (!Waiting(c))
            {
                return Result.Failure(Error.Conflict("curriculum.not_submitted", "Only a curriculum waiting for the county is decided."));
            }

            if (c.AuthorOrgId is { } org
                && (await directory.GetMembershipsAsync(actor, ct).ConfigureAwait(false)).Any(m => m.OrganisationId.Value == org))
            {
                return Result.Failure(Error.Forbidden("curriculum.own", "Someone outside the organisation that wrote it decides on it."));
            }

            DateTimeOffset now = clock.StoredNow();
            (string state, string action, string key) = decision switch
            {
                CurriculumDecisions.Vet => (CurriculumReviewStates.Vetted, Vetted, "notify.curriculum.vetted"),
                CurriculumDecisions.Changes => (CurriculumReviewStates.ChangesRequested, ChangesRequested, "notify.curriculum.changes"),
                _ => (CurriculumReviewStates.Rejected, Rejected, "notify.curriculum.rejected"),
            };
            c.ReviewState = state;
            c.ReviewNote = why;
            c.ReviewedBy = actor.Value;
            c.ReviewedAt = now;
            c.UpdatedAt = now;
            if (decision == CurriculumDecisions.Vet)
            {
                c.Status = CurriculumStatuses.Published;
                c.PublishedAt = now;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(action, c.Id, ct).ConfigureAwait(false);

            if (c.SubmittedBy is { } submitter && submitter != actor.Value)
            {
                string link = c.AuthorOrgId is { } authorOrg ? $"/provider/orgs/{authorOrg:D}/curriculum/{c.Id:D}" : $"/organiser/curriculum/{c.Id:D}";
                Dictionary<string, string> words = new(StringComparer.Ordinal) { ["title"] = c.Title };
                await db.PublishAsync(tenant.TenantId, new NotificationRequested(
                    submitter, NoticeKind, key, words, link,
                    $"curriculum.{decision}:{c.Id:N}:{now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)}"), ct).ConfigureAwait(false);
            }

            return Result.Success();
        }, cancellationToken);

    // ---- readers -----------------------------------------------------------------------------

    /// <summary>The library: every vetted curriculum in it, by title. For adults with a role at an organisation, and the county's organisers.</summary>
    public Task<Result<IReadOnlyList<CurriculumRow>>> LibraryAsync(UserId reader, bool organiser, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            if (await RefusedAsync(reader, organiser, ct).ConfigureAwait(false) is { } refused)
            {
                return Result<IReadOnlyList<CurriculumRow>>.Failure(refused);
            }

            List<CurriculumRecord> rows = await db.Curricula.AsNoTracking().Where(c => c.Status == CurriculumStatuses.Published)
                .OrderBy(c => c.Title).ThenBy(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
            return Result<IReadOnlyList<CurriculumRow>>.Success(await RowsAsync(rows, ct).ConfigureAwait(false));
        }, cancellationToken);

    /// <summary>One curriculum in the library, by its address.</summary>
    public Task<Result<CurriculumView>> ReadAsync(UserId reader, bool organiser, string slug, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            if (await RefusedAsync(reader, organiser, ct).ConfigureAwait(false) is { } refused)
            {
                return Result<CurriculumView>.Failure(refused);
            }

            CurriculumRecord? c = await db.Curricula.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Slug == slug && x.Status == CurriculumStatuses.Published, ct).ConfigureAwait(false);
            return c is null ? Result<CurriculumView>.Failure(NoCurriculum()) : Result<CurriculumView>.Success(await ViewAsync(c, ct).ConfigureAwait(false));
        }, cancellationToken);

    // ---- adoption ----------------------------------------------------------------------------

    /// <summary>The curricula an organisation uses, archived ones too, newest first.</summary>
    public Task<IReadOnlyList<AdoptionView>> AdoptionsAsync(OrganisationId org, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<AdoptionView>>(async ct =>
        {
            var rows = await (from a in db.CurriculumAdoptions.AsNoTracking()
                              join c in db.Curricula.AsNoTracking() on a.CurriculumId equals c.Id
                              where a.OrgId == org.Value
                              orderby a.AdoptedAt descending, a.Id
                              select new { a, c.Slug, c.Title, c.Status })
                .ToListAsync(ct).ConfigureAwait(false);
            Dictionary<Guid, string?> titles = [];
            foreach (Guid listing in rows.Where(r => r.a.ListingId is not null).Select(r => r.a.ListingId!.Value).Distinct())
            {
                titles[listing] = (await listings.GetForReviewAsync(tenant.TenantId, listing, tenant.Locale.Code, ct).ConfigureAwait(false))?.Title;
            }

            return [.. rows.Select(r => new AdoptionView(r.a.Id, r.a.CurriculumId, r.Slug, r.Title, r.Status, r.a.ListingId,
                r.a.ListingId is { } l ? titles.GetValueOrDefault(l) : null, r.a.Note, r.a.AdoptedAt))];
        }, cancellationToken);

    /// <summary>
    /// Records an organisation using a vetted curriculum, for one of its own listings or in general.
    /// The listing's public page then says it follows the curriculum.
    /// </summary>
    public Task<Result<Guid>> AdoptAsync(OrganisationId org, Guid curriculumId, Guid? listingId, string? note, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            string? why = Optional(note);
            if (why is { Length: > MaxAdoptionNote })
            {
                return Result<Guid>.Failure(Error.Validation("curriculum.adoption_note", $"A note of up to {MaxAdoptionNote} characters."));
            }

            CurriculumRecord? c = await db.Curricula.AsNoTracking().FirstOrDefaultAsync(x => x.Id == curriculumId, ct).ConfigureAwait(false);
            if (c is null || (c.Status == CurriculumStatuses.Draft && c.AuthorOrgId != org.Value))
            {
                return Result<Guid>.Failure(NoCurriculum());
            }

            if (c.Status != CurriculumStatuses.Published)
            {
                return Result<Guid>.Failure(Error.Conflict("curriculum.not_vetted", "Only a curriculum in the library is adopted."));
            }

            if (listingId is { } listing
                && (await listings.GetForReviewAsync(tenant.TenantId, listing, tenant.Locale.Code, ct).ConfigureAwait(false))?.OrganisationId != org)
            {
                return Result<Guid>.Failure(Error.NotFound("curriculum.no_listing", "Your organisation has no listing with that id."));
            }

            if (await db.CurriculumAdoptions.AnyAsync(a => a.CurriculumId == curriculumId && a.OrgId == org.Value && a.ListingId == listingId, ct).ConfigureAwait(false))
            {
                return Result<Guid>.Failure(Error.Conflict("curriculum.adopted", listingId is null
                    ? "Your organisation already uses this curriculum."
                    : "That listing already follows this curriculum."));
            }

            CurriculumAdoptionRecord made = new()
            {
                Id = UuidV7.NewId(),
                TenantId = tenant.TenantId.Value,
                CurriculumId = curriculumId,
                OrgId = org.Value,
                ListingId = listingId,
                AdoptedBy = actor.Value,
                AdoptedAt = clock.StoredNow(),
                Note = why,
            };
            db.CurriculumAdoptions.Add(made);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Adopted, curriculumId, ct, ("org", org.Value.ToString()), ("listing", listingId?.ToString() ?? "none")).ConfigureAwait(false);
            return Result<Guid>.Success(made.Id);
        }, cancellationToken);

    /// <summary>Stops an organisation using a curriculum (for that listing, or in general).</summary>
    public Task<Result> UnadoptAsync(OrganisationId org, Guid adoptionId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            CurriculumAdoptionRecord? a = await db.CurriculumAdoptions.FirstOrDefaultAsync(x => x.Id == adoptionId && x.OrgId == org.Value, ct).ConfigureAwait(false);
            if (a is null)
            {
                return Result.Failure(Error.NotFound("curriculum.no_adoption", "Your organisation doesn't use that curriculum."));
            }

            db.CurriculumAdoptions.Remove(a);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Unadopted, a.CurriculumId, ct, ("org", org.Value.ToString()), ("listing", a.ListingId?.ToString() ?? "none")).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>The vetted curricula a listing follows, for its public page. Archived ones aren't shown. Not audited: it's public.</summary>
    public Task<IReadOnlyList<ListingCurriculum>> ForListingAsync(Guid listingId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<ListingCurriculum>>(async ct =>
        {
            var rows = await (from a in db.CurriculumAdoptions.AsNoTracking()
                              join c in db.Curricula.AsNoTracking() on a.CurriculumId equals c.Id
                              where a.ListingId == listingId && c.Status == CurriculumStatuses.Published
                              orderby c.Title, c.Id
                              select new { c.Title, c.AuthorOrgId })
                .ToListAsync(ct).ConfigureAwait(false);
            Dictionary<Guid, string?> names = await NamesAsync(rows.Select(r => r.AuthorOrgId), ct).ConfigureAwait(false);
            return [.. rows.Select(r => new ListingCurriculum(r.Title, r.AuthorOrgId is { } o ? names.GetValueOrDefault(o) : null))];
        }, cancellationToken);

    // ---- helpers -----------------------------------------------------------------------------

    private static bool Waiting(CurriculumRecord c) => c.ReviewState is CurriculumReviewStates.Submitted or CurriculumReviewStates.InReview;

    /// <summary>An organisation's own (or, with null, the county's own) curriculum, tracked for change.</summary>
    private Task<CurriculumRecord?> OwnAsync(OrganisationId? author, Guid curriculumId, CancellationToken ct)
    {
        Guid? org = author?.Value;
        return db.Curricula.FirstOrDefaultAsync(c => c.Id == curriculumId && c.AuthorOrgId == org, ct);
    }

    /// <summary>Why a curriculum's content can't change now, or null while it's a draft or sent back.</summary>
    private static Error? Unchangeable(CurriculumRecord c) => c.ReviewState switch
    {
        CurriculumReviewStates.Draft or CurriculumReviewStates.ChangesRequested => null,
        CurriculumReviewStates.Submitted or CurriculumReviewStates.InReview => UnderReview(),
        CurriculumReviewStates.Rejected => Error.Conflict("curriculum.rejected", "The county rejected this curriculum. Delete it, or write a new one."),
        _ => Fixed(),
    };

    private async Task<Error?> RefusedAsync(UserId reader, bool organiser, CancellationToken ct)
    {
        if (organiser)
        {
            return null;
        }

        if (await identity.IsMinorAsync(reader, ct).ConfigureAwait(false))
        {
            return Error.Forbidden("curriculum.adults_only", "The curriculum library is for the adults who run programmes.");
        }

        return (await directory.GetMembershipsAsync(reader, ct).ConfigureAwait(false)).Count == 0
            ? Error.Forbidden("curriculum.no_role", "The curriculum library is for people who hold a role at an organisation.")
            : null;
    }

    private async Task<IReadOnlyList<CurriculumRow>> RowsAsync(List<CurriculumRecord> rows, CancellationToken ct)
    {
        List<Guid> ids = [.. rows.Select(c => c.Id)];
        Dictionary<Guid, int> adoptions = await db.CurriculumAdoptions.AsNoTracking().Where(a => ids.Contains(a.CurriculumId))
            .GroupBy(a => a.CurriculumId).Select(g => new { g.Key, Count = g.Select(a => a.OrgId).Distinct().Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct).ConfigureAwait(false);
        Dictionary<Guid, string?> names = await NamesAsync(rows.Select(c => c.AuthorOrgId), ct).ConfigureAwait(false);
        return [.. rows.Select(c => new CurriculumRow(c.Id, c.Slug, c.Title, c.Summary, c.AgeMin, c.AgeMax, c.AuthorOrgId,
            c.AuthorOrgId is { } o ? names.GetValueOrDefault(o) : null, c.ReviewState, c.Status, c.SubmittedAt, c.SessionCount, c.TotalHours,
            adoptions.GetValueOrDefault(c.Id)))];
    }

    private async Task<Dictionary<Guid, string?>> NamesAsync(IEnumerable<Guid?> orgs, CancellationToken ct)
    {
        Dictionary<Guid, string?> names = [];
        foreach (Guid org in orgs.OfType<Guid>().Distinct())
        {
            names[org] = await directory.GetOrganisationNameAsync(new OrganisationId(org), ct).ConfigureAwait(false);
        }

        return names;
    }

    private async Task<CurriculumView> ViewAsync(CurriculumRecord c, CancellationToken ct)
    {
        List<CurriculumSessionView> sessions = await db.CurriculumSessions.AsNoTracking().Where(s => s.CurriculumId == c.Id).OrderBy(s => s.SortOrder)
            .Select(s => new CurriculumSessionView(s.Id, s.SortOrder, s.Title, s.ObjectivesMd, s.PlanMd, s.Minutes)).ToListAsync(ct).ConfigureAwait(false);
        List<CurriculumResourceView> resources = await db.CurriculumResources.AsNoTracking().Where(r => r.CurriculumId == c.Id && r.ExternalUrl != null)
            .OrderBy(r => r.SortOrder).Select(r => new CurriculumResourceView(r.Id, r.Label, r.ExternalUrl!, r.ResourceKind, r.SessionId))
            .ToListAsync(ct).ConfigureAwait(false);
        int adoptions = await db.CurriculumAdoptions.AsNoTracking().Where(a => a.CurriculumId == c.Id).Select(a => a.OrgId).Distinct().CountAsync(ct).ConfigureAwait(false);
        string? author = c.AuthorOrgId is { } org ? await directory.GetOrganisationNameAsync(new OrganisationId(org), ct).ConfigureAwait(false) : null;
        return new CurriculumView(c.Id, c.Slug, c.Title, c.Summary, c.AgeMin, c.AgeMax, c.Licence, c.AuthorOrgId, author, c.ReviewState, c.ReviewNote,
            c.Status, c.SubmittedAt, c.ReviewedAt, c.PublishedAt, c.TotalHours, adoptions, sessions, resources);
    }

    private static Error? CheckSessions(List<CurriculumSessionInput> sessions)
    {
        if (sessions.Count > MaxSessions)
        {
            return Error.Validation("curriculum.too_many_sessions", $"Up to {MaxSessions} sessions.");
        }

        foreach (CurriculumSessionInput s in sessions)
        {
            string? title = Optional(s.Title);
            if (title is null or { Length: > MaxTitle } || Optional(s.Objectives) is { Length: > MaxObjectives } || Optional(s.Plan) is { Length: > MaxPlan })
            {
                return Error.Validation("curriculum.session_text",
                    $"Each session needs a title of up to {MaxTitle} characters; what it's for in up to {MaxObjectives}, and its plan in up to {MaxPlan}.");
            }

            if (s.Minutes is < 1 or > 600)
            {
                return Error.Validation("curriculum.session_minutes", "A session takes 1 to 600 minutes, or say nothing.");
            }
        }

        return null;
    }

    private static Error? CheckResources(List<CurriculumResourceInput> resources, int sessions)
    {
        if (resources.Count > MaxResources)
        {
            return Error.Validation("curriculum.too_many_resources", $"Up to {MaxResources} resources.");
        }

        foreach (CurriculumResourceInput r in resources)
        {
            string? label = Optional(r.Label);
            string? link = Optional(r.Link);
            if (label is null or { Length: > MaxLabel })
            {
                return Error.Validation("curriculum.resource_label", $"Each resource needs a name of up to {MaxLabel} characters.");
            }

            if (link is null || link.Length > MaxLink || !Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                return Error.Validation("curriculum.resource_link", "Each resource is a link that starts with https://.");
            }

            if (Optional(r.Kind) is { } kind && !CurriculumResourceKinds.All.Contains(kind, StringComparer.Ordinal))
            {
                return Error.Validation("curriculum.resource_kind", "Choose what kind of resource it is.");
            }

            if (r.Session is { } n && (n < 1 || n > sessions))
            {
                return Error.Validation("curriculum.resource_session", "A resource is for the whole curriculum or one of its sessions.");
            }
        }

        return null;
    }

    private static bool IsBlank(CurriculumSessionInput s) =>
        Optional(s.Title) is null && Optional(s.Objectives) is null && Optional(s.Plan) is null && s.Minutes is null;

    private static bool IsBlank(CurriculumResourceInput r) => Optional(r.Label) is null && Optional(r.Link) is null;

    private Task AuditAsync(string action, Guid curriculumId, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "curriculum",
            SubjectIds = [curriculumId],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static string? Optional(string? text) => text?.Trim() is { Length: > 0 } t ? t : null;

    private static Error NoCurriculum() => Error.NotFound("curriculum.no_curriculum", "There's no such curriculum.");

    private static Error UnderReview() => Error.Conflict("curriculum.under_review", "It's waiting for the county; it can't change until they decide.");

    private static Error Fixed() => Error.Conflict("curriculum.fixed", "A vetted curriculum stays as it was vetted; archive it and write a new one to change it.");

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugShape();

    private static bool SlugOk(string slug) => slug.Length is >= 3 and <= 60 && SlugShape().IsMatch(slug);
}

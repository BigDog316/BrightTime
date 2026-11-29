using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Landscape.Assets;
using BrightTime.Modules.Landscape.Contracts;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;

namespace BrightTime.Modules.Landscape.Field;

/// <summary>A campaign as an organiser writes it (D138).</summary>
public sealed record CampaignInput(
    string? Name,
    string? Protocol,
    DateOnly? StartsOn,
    DateOnly? EndsOn,
    IReadOnlyList<string>? TargetKinds,
    bool RequiresPhoto,
    int? MinCollectorAge);

/// <summary>A campaign in the organisers' list.</summary>
public sealed record CampaignRow(Guid Id, string Name, string Status, DateOnly StartsOn, DateOnly? EndsOn, int Assignments, int Pending);

/// <summary>One assignment: a collector sent to a neighbourhood, with their supervisor, and how it stands.</summary>
public sealed record AssignmentView(
    Guid Id,
    Guid CampaignId,
    string CampaignName,
    string CampaignStatus,
    Guid CollectorUserId,
    Guid? SupervisorUserId,
    Guid? NeighbourhoodId,
    string State,
    DateTimeOffset AssignedAt,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? CompletedAt,
    string? ReviewNote,
    int Observations,
    int Pending);

/// <summary>A campaign with its assignments.</summary>
public sealed record CampaignView(
    Guid Id,
    string Name,
    string? Protocol,
    DateOnly StartsOn,
    DateOnly? EndsOn,
    IReadOnlyList<string> TargetKinds,
    bool RequiresPhoto,
    int MinCollectorAge,
    string Status,
    IReadOnlyList<AssignmentView> Assignments);

/// <summary>An asset already in the inventory near a collector, so they confirm it rather than add it again.</summary>
public sealed record BundleAsset(Guid Id, string Kind, string Name, string? Address, double Latitude, double Longitude, string Status);

/// <summary>A feature a collector can tick.</summary>
public sealed record BundleFeature(Guid Id, string Code, string Name);

/// <summary>
/// What a collector's device takes into the field for an assignment (D138): the campaign's
/// protocol, the neighbourhood's outline, the assets there, the features to tick and the kinds.
/// </summary>
public sealed record FieldBundle(
    AssignmentView Assignment,
    string? Protocol,
    IReadOnlyList<string> TargetKinds,
    bool RequiresPhoto,
    DateOnly? EndsOn,
    NeighbourhoodShape? Area,
    IReadOnlyList<BundleAsset> Assets,
    IReadOnlyList<BundleFeature> Features,
    IReadOnlyList<string> Kinds);

/// <summary>
/// One observation as a device sends it (D138). <see cref="ClientRecordId"/> is the device's own id
/// for it: sending it again, from the same device, changes nothing.
/// </summary>
public sealed record ObservationInput(
    Guid ClientRecordId,
    Guid AssignmentId,
    string? Kind,
    Guid? AssetId,
    string? AssetKind,
    string? Name,
    IReadOnlyList<Guid>? Features,
    string? Note,
    double? Latitude,
    double? Longitude,
    decimal? AccuracyM,
    DateTimeOffset? CapturedAt);

/// <summary>How one synced observation fared: <see cref="FieldSyncOutcomes"/>, with the server's id, or why it was refused.</summary>
public sealed record SyncResult(Guid ClientRecordId, Guid? Id, string Status, string? Code);

/// <summary>An observation, as organisers, its supervisor and its collector see it. The collector isn't named.</summary>
public sealed record ObservationView(
    Guid Id,
    Guid? AssignmentId,
    string CampaignName,
    Guid? AssignmentNeighbourhoodId,
    string Kind,
    Guid? AssetId,
    string? AssetName,
    string? AssetKind,
    string? Name,
    IReadOnlyList<Guid> Features,
    string? Note,
    double Latitude,
    double Longitude,
    decimal? AccuracyM,
    DateTimeOffset CapturedAt,
    DateTimeOffset ReceivedAt,
    bool HasPhoto,
    string ReviewState,
    string? ReviewNote,
    bool OutsideArea);

/// <summary>An assignment someone supervises, with its observations.</summary>
public sealed record SupervisedAssignment(AssignmentView Assignment, IReadOnlyList<ObservationView> Observations);

/// <summary>
/// Field collection (M7, D138): campaigns, in which the county's organisers send collectors (young
/// people of the campaign's minimum age, and adults) to a neighbourhood with a supervisor; the
/// collector's device takes an offline bundle, records new assets, confirmations and closures with
/// the place's coordinates and perhaps a photo, and syncs them; organisers review each one, and an
/// accepted one changes the inventory.
/// </summary>
/// <remarks>
/// <para>
/// <b>Safety (plan/07, T15).</b> Every assignment has a supervisor from the start: an organiser,
/// or an adult staff member holding every clearance the county requires (D99), never the collector.
/// Only the asset's location is recorded, never where the collector went. A young person whose
/// guardian decides for them needs the guardian's location-use consent to collect, and media-capture
/// consent for a campaign that asks for photos or to add one; consent is checked again at each sync.
/// Assignment areas are shown to organisers, the supervisor and the collector, never publicly.
/// </para>
/// <para>
/// <b>Syncing</b> is idempotent: an observation is the device's (<c>device_id</c>,
/// <c>client_record_id</c>), and the same one sent again is answered with the first one's id. Each
/// record is accepted or refused on its own. Photos follow, one per observation, private.
/// </para>
/// <para>
/// <b>Accepting</b> a new asset adds a proposed one (source <c>field_collection</c>) for the asset
/// review; a confirmation updates when it was last seen, adds the features seen, and makes it
/// corroborated once two collectors have seen it; a closure closes it. A photo goes to the asset's
/// photos, waiting for review (D137). The caller checks <c>field.review</c> for organisers.
/// </para>
/// </remarks>
public sealed class FieldWork(
    LandscapeDbContext db,
    ITenantContext tenant,
    AuditTrail audit,
    IClock clock,
    IGeographyQueries geography,
    ITaxonomyQueries taxonomy,
    IMediaLibrary media,
    IIdentityQueries identity,
    IDirectoryQueries directory,
    IClearanceGate clearances)
{
    public const string CampaignSaved = "landscape.field.campaign_saved";
    public const string CampaignMoved = "landscape.field.campaign_status";
    public const string Assigned = "landscape.field.assigned";
    public const string Submitted = "landscape.field.assignment_submitted";
    public const string AssignmentAccepted = "landscape.field.assignment_accepted";
    public const string AssignmentReturned = "landscape.field.assignment_returned";
    public const string Synced = "landscape.field.observations_synced";
    public const string PhotoAdded = "landscape.field.photo_added";
    public const string Reviewed = "landscape.field.observation_reviewed";

    /// <summary>Who reviews field work (plan/04): Identity holds the permission's name.</summary>
    public const string ReviewPermission = "field.review";

    public const int MaxName = 120;
    public const int MaxProtocol = 8000;
    public const int MaxNote = 1000;
    public const int MaxObservedName = 200;
    public const int MaxBatch = 100;
    public const int MaxDeviceId = 100;

    /// <summary>How far ahead of the server's clock a device's capture time may be, for clocks that drift.</summary>
    public static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(10);

    private static readonly string[] Syncing = [FieldAssignmentStates.Assigned, FieldAssignmentStates.InProgress, FieldAssignmentStates.Returned];

    // ---- organisers: campaigns -----------------------------------------------------------------

    /// <summary>Every campaign, newest first, with its assignments and observations waiting.</summary>
    public Task<IReadOnlyList<CampaignRow>> CampaignsAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<CampaignRow>>(async ct =>
        {
            List<FieldCampaignRecord> campaigns = await db.FieldCampaigns.AsNoTracking().OrderByDescending(c => c.StartsOn).ThenBy(c => c.Name).ToListAsync(ct).ConfigureAwait(false);
            Dictionary<Guid, int> assignments = await db.FieldAssignments.AsNoTracking().GroupBy(a => a.CampaignId)
                .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct).ConfigureAwait(false);
            Dictionary<Guid, int> pending = await db.FieldObservations.AsNoTracking().Where(o => o.ReviewState == FieldReviewStates.Pending).GroupBy(o => o.CampaignId)
                .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct).ConfigureAwait(false);
            return [.. campaigns.Select(c => new CampaignRow(c.Id, c.Name, c.Status, c.StartsOn, c.EndsOn, assignments.GetValueOrDefault(c.Id), pending.GetValueOrDefault(c.Id)))];
        }, cancellationToken);

    /// <summary>One campaign with its assignments.</summary>
    public Task<CampaignView?> CampaignAsync(Guid campaignId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            FieldCampaignRecord? c = await db.FieldCampaigns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == campaignId, ct).ConfigureAwait(false);
            if (c is null)
            {
                return null;
            }

            List<FieldAssignmentRecord> rows = await db.FieldAssignments.AsNoTracking().Where(a => a.CampaignId == campaignId)
                .OrderBy(a => a.AssignedAt).ThenBy(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
            return (CampaignView?)new CampaignView(c.Id, c.Name, c.ProtocolMd, c.StartsOn, c.EndsOn, c.TargetAssetKinds, c.RequiresPhoto, c.MinCollectorAge, c.Status,
                await ViewsAsync(rows, ct).ConfigureAwait(false));
        }, cancellationToken);

    /// <summary>Writes a new campaign, planning, or changes one that isn't closed.</summary>
    public Task<Result<Guid>> SaveCampaignAsync(Guid? campaignId, CampaignInput input, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(input);
            string? name = Optional(input.Name);
            string? protocol = Optional(input.Protocol);
            if (name is null or { Length: > MaxName } || protocol is { Length: > MaxProtocol })
            {
                return Result<Guid>.Failure(Error.Validation("field.campaign_text", $"A name of up to {MaxName} characters, and a protocol of up to {MaxProtocol}."));
            }

            if (input.StartsOn is not { } starts || input.EndsOn < starts)
            {
                return Result<Guid>.Failure(Error.Validation("field.campaign_dates", "Give a start date, and an end no earlier than it."));
            }

            List<string> kinds = [.. (input.TargetKinds ?? []).Select(k => k.Trim()).Where(k => k.Length > 0).Distinct(StringComparer.Ordinal)];
            if (kinds.Any(k => !AssetKinds.All.Contains(k, StringComparer.Ordinal)))
            {
                return Result<Guid>.Failure(Error.Validation("field.campaign_kinds", "Choose the kinds of place to look for from the list."));
            }

            int age = input.MinCollectorAge ?? 14;
            if (age is < 13 or > 99)
            {
                return Result<Guid>.Failure(Error.Validation("field.campaign_age", "A minimum collector age of 13 to 99."));
            }

            DateTimeOffset now = clock.StoredNow();
            FieldCampaignRecord? c = null;
            if (campaignId is { } id)
            {
                c = await db.FieldCampaigns.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                if (c is null)
                {
                    return Result<Guid>.Failure(NoCampaign());
                }

                if (c.Status == FieldCampaignStatuses.Closed)
                {
                    return Result<Guid>.Failure(Error.Conflict("field.campaign_closed", "The campaign is closed."));
                }
            }
            else
            {
                c = new FieldCampaignRecord
                {
                    Id = UuidV7.NewId(),
                    TenantId = tenant.TenantId.Value,
                    Status = FieldCampaignStatuses.Planning,
                    CreatedBy = actor.Value,
                    CreatedAt = now,
                };
                db.FieldCampaigns.Add(c);
            }

            c.Name = name;
            c.ProtocolMd = protocol;
            c.StartsOn = starts;
            c.EndsOn = input.EndsOn;
            c.TargetAssetKinds = [.. kinds];
            c.RequiresPhoto = input.RequiresPhoto;
            c.MinCollectorAge = (short)age;
            c.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(CampaignSaved, [c.Id], ct).ConfigureAwait(false);
            return Result<Guid>.Success(c.Id);
        }, cancellationToken);

    /// <summary>Starts, pauses, resumes or closes a campaign: planning or paused to active, active to paused, and either to closed.</summary>
    public Task<Result> MoveCampaignAsync(Guid campaignId, string status, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            FieldCampaignRecord? c = await db.FieldCampaigns.FirstOrDefaultAsync(x => x.Id == campaignId, ct).ConfigureAwait(false);
            if (c is null)
            {
                return Result.Failure(NoCampaign());
            }

            bool allowed = (c.Status, status) switch
            {
                (FieldCampaignStatuses.Planning or FieldCampaignStatuses.Paused, FieldCampaignStatuses.Active) => true,
                (FieldCampaignStatuses.Active, FieldCampaignStatuses.Paused) => true,
                (FieldCampaignStatuses.Planning or FieldCampaignStatuses.Active or FieldCampaignStatuses.Paused, FieldCampaignStatuses.Closed) => true,
                _ => false,
            };
            if (!allowed)
            {
                return Result.Failure(Error.Conflict("field.campaign_move", "The campaign can't move to that state from where it is."));
            }

            c.Status = status;
            c.UpdatedAt = clock.StoredNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(CampaignMoved, [c.Id], ct, ("status", status)).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    // ---- organisers: assignments ----------------------------------------------------------------

    /// <summary>
    /// Sends a collector to a neighbourhood for a campaign, with a supervisor. Refused for a collector
    /// under the campaign's minimum age, a guardian-managed young person without the guardian's
    /// consents, or a supervisor who isn't a cleared adult (an organiser, or staff holding every
    /// clearance the county requires).
    /// </summary>
    public Task<Result<Guid>> AssignAsync(Guid campaignId, UserId collector, Guid neighbourhoodId, UserId supervisor, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            FieldCampaignRecord? c = await db.FieldCampaigns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == campaignId, ct).ConfigureAwait(false);
            if (c is null)
            {
                return Result<Guid>.Failure(NoCampaign());
            }

            if (c.Status == FieldCampaignStatuses.Closed)
            {
                return Result<Guid>.Failure(Error.Conflict("field.campaign_closed", "The campaign is closed."));
            }

            if ((await geography.GetNeighbourhoodNamesAsync([neighbourhoodId], Locale.Default.Code, ct).ConfigureAwait(false)).Count == 0)
            {
                return Result<Guid>.Failure(Error.Validation("field.neighbourhood", "Choose one of the county's neighbourhoods."));
            }

            if (collector == supervisor)
            {
                return Result<Guid>.Failure(Error.Validation("field.supervisor_self", "Someone else supervises the collector."));
            }

            if (await CollectorProblemAsync(collector, c, clock.TodayIn(tenant.TimeZone), ct).ConfigureAwait(false) is { } refused)
            {
                return Result<Guid>.Failure(refused);
            }

            if (!await CanSuperviseAsync(supervisor, ct).ConfigureAwait(false))
            {
                return Result<Guid>.Failure(Error.Validation("field.supervisor",
                    "A supervisor is one of the county's organisers, or an adult on an organisation's staff with every clearance the county requires."));
            }

            if (await db.FieldAssignments.AnyAsync(a => a.CampaignId == campaignId && a.CollectorUserId == collector.Value && a.NeighbourhoodId == neighbourhoodId, ct).ConfigureAwait(false))
            {
                return Result<Guid>.Failure(Error.Conflict("field.assigned", "That collector is already assigned to that neighbourhood in this campaign."));
            }

            FieldAssignmentRecord a = new()
            {
                Id = UuidV7.NewId(),
                TenantId = tenant.TenantId.Value,
                CampaignId = campaignId,
                CollectorUserId = collector.Value,
                SupervisorUserId = supervisor.Value,
                NeighbourhoodId = neighbourhoodId,
                State = FieldAssignmentStates.Assigned,
                AssignedAt = clock.StoredNow(),
                AssignedBy = actor.Value,
            };
            db.FieldAssignments.Add(a);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Assigned, [a.Id, collector.Value], ct, ("supervisor", supervisor.Value.ToString())).ConfigureAwait(false);
            return Result<Guid>.Success(a.Id);
        }, cancellationToken);

    /// <summary>Accepts a submitted assignment: nothing more is synced to it.</summary>
    public Task<Result> AcceptAssignmentAsync(Guid assignmentId, CancellationToken cancellationToken = default) =>
        MoveAssignmentAsync(assignmentId, AssignmentAccepted, a =>
        {
            a.State = FieldAssignmentStates.Accepted;
            a.CompletedAt = clock.StoredNow();
            a.ReviewNote = null;
        }, cancellationToken);

    /// <summary>Sends a submitted assignment back with a note: the collector records more and submits again.</summary>
    public Task<Result> ReturnAssignmentAsync(Guid assignmentId, string? note, CancellationToken cancellationToken = default)
    {
        string? why = Optional(note);
        return why is null or { Length: > MaxNote }
            ? Task.FromResult(Result.Failure(Error.Validation("field.note", $"Say why, in up to {MaxNote} characters.")))
            : MoveAssignmentAsync(assignmentId, AssignmentReturned, a =>
            {
                a.State = FieldAssignmentStates.Returned;
                a.ReviewNote = why;
            }, cancellationToken);
    }

    // ---- organisers: review -------------------------------------------------------------------

    /// <summary>Observations waiting for review, the longest waiting first; one campaign's if asked.</summary>
    public Task<IReadOnlyList<ObservationView>> ReviewQueueAsync(Guid? campaignId = null, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            IQueryable<FieldObservationRecord> q = db.FieldObservations.AsNoTracking().Where(o => o.ReviewState == FieldReviewStates.Pending);
            if (campaignId is { } id)
            {
                q = q.Where(o => o.CampaignId == id);
            }

            return await ObservationViewsAsync(await q.OrderBy(o => o.ReceivedAt).ThenBy(o => o.Id).Take(500).ToListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    /// An organiser's decision on an observation: accepted, it changes the inventory; rejected, or
    /// needing a follow-up, with a note. A rejected one's photo is removed.
    /// </summary>
    public async Task<Result> ReviewAsync(Guid observationId, string decision, string? note, UserId actor, CancellationToken cancellationToken = default)
    {
        if (!FieldDecisions.All.Contains(decision, StringComparer.Ordinal))
        {
            return Result.Failure(Error.Validation("field.decision", "Accept it, reject it, or mark it for a follow-up."));
        }

        string? why = Optional(note);
        if (why is { Length: > MaxNote } || (why is null && decision != FieldDecisions.Accept))
        {
            return Result.Failure(Error.Validation("field.note", $"Say why, in up to {MaxNote} characters."));
        }

        Result<Guid?> done = await db.InTransactionAsync(async ct =>
        {
            FieldObservationRecord? o = await db.FieldObservations.FirstOrDefaultAsync(x => x.Id == observationId, ct).ConfigureAwait(false);
            if (o is null)
            {
                return Result<Guid?>.Failure(NoObservation());
            }

            if (o.ReviewState is FieldReviewStates.Accepted or FieldReviewStates.Rejected)
            {
                return Result<Guid?>.Failure(Error.Conflict("field.reviewed", "That observation has been decided."));
            }

            DateTimeOffset now = clock.StoredNow();
            Guid? removePhoto = null;
            if (decision == FieldDecisions.Accept)
            {
                if (await ApplyAsync(o, actor, now, ct).ConfigureAwait(false) is { } problem)
                {
                    return Result<Guid?>.Failure(problem);
                }
            }
            else if (decision == FieldDecisions.Reject && o.PhotoMediaId is { } photo)
            {
                removePhoto = photo;
                o.PhotoMediaId = null;
            }

            o.ReviewState = decision switch
            {
                FieldDecisions.Accept => FieldReviewStates.Accepted,
                FieldDecisions.Reject => FieldReviewStates.Rejected,
                _ => FieldReviewStates.NeedsFollowup,
            };
            o.ReviewedBy = actor.Value;
            o.ReviewedAt = now;
            o.ReviewNote = why;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Reviewed, [o.Id], ct, ("decision", decision)).ConfigureAwait(false);
            return Result<Guid?>.Success(removePhoto);
        }, cancellationToken).ConfigureAwait(false);
        if (!done.IsSuccess)
        {
            return Result.Failure(done.Error!);
        }

        if (done.Value is { } gone)
        {
            await media.RemoveAsync(gone, actor, cancellationToken).ConfigureAwait(false);
        }

        return Result.Success();
    }

    /// <summary>An observation's photo, for organisers and its supervisor; null when there's none, or they may not see it.</summary>
    public async Task<MediaFile?> ObservationPhotoAsync(Guid observationId, UserId viewer, bool organiser, CancellationToken cancellationToken = default)
    {
        Guid? photo = await db.InTransactionAsync(async ct =>
        {
            var found = await (from o in db.FieldObservations.AsNoTracking()
                               join a in db.FieldAssignments.AsNoTracking() on o.AssignmentId equals a.Id into joined
                               from a in joined.DefaultIfEmpty()
                               where o.Id == observationId
                               select new { o.PhotoMediaId, Supervisor = a == null ? null : a.SupervisorUserId, o.CollectorUserId }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return found is not null && (organiser || found.Supervisor == viewer.Value || found.CollectorUserId == viewer.Value) ? found.PhotoMediaId : null;
        }, cancellationToken).ConfigureAwait(false);
        return photo is { } id ? await media.GetAsync(id, cancellationToken).ConfigureAwait(false) : null;
    }

    // ---- collectors ----------------------------------------------------------------------------

    /// <summary>The collector's assignments, the open ones first.</summary>
    public Task<IReadOnlyList<AssignmentView>> MyAssignmentsAsync(UserId collector, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            List<FieldAssignmentRecord> rows = await db.FieldAssignments.AsNoTracking().Where(a => a.CollectorUserId == collector.Value)
                .OrderBy(a => a.State == FieldAssignmentStates.Accepted ? 1 : 0).ThenByDescending(a => a.AssignedAt).ToListAsync(ct).ConfigureAwait(false);
            return await ViewsAsync(rows, ct).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>What the collector's device takes into the field for one of their assignments.</summary>
    public Task<Result<FieldBundle>> BundleAsync(UserId collector, Guid assignmentId, string locale, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            FieldAssignmentRecord? a = await db.FieldAssignments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == assignmentId && x.CollectorUserId == collector.Value, ct).ConfigureAwait(false);
            if (a is null)
            {
                return Result<FieldBundle>.Failure(NoAssignment());
            }

            FieldCampaignRecord c = await db.FieldCampaigns.AsNoTracking().FirstAsync(x => x.Id == a.CampaignId, ct).ConfigureAwait(false);
            AssignmentView view = (await ViewsAsync([a], ct).ConfigureAwait(false))[0];
            NeighbourhoodShape? area = (await geography.GetNeighbourhoodsAsync(locale, ct).ConfigureAwait(false)).FirstOrDefault(h => h.Id == a.NeighbourhoodId);
            // The point comes back whole: PostGIS has no x or y of a geography.
            List<BundleAsset> assets = [.. (await db.Assets.AsNoTracking()
                    .Where(x => x.NeighbourhoodId == a.NeighbourhoodId && (x.Status == AssetStatuses.Verified || x.Status == AssetStatuses.Proposed))
                    .OrderBy(x => x.Name).Take(5000).ToListAsync(ct).ConfigureAwait(false))
                .Select(x => new BundleAsset(x.Id, x.AssetKind, x.Name, x.AddressLine1, x.Location.Y, x.Location.X, x.Status))];
            List<BundleFeature> features = [.. (await taxonomy.GetVocabularyAsync(AssetInventory.FeatureVocabulary, locale, ct).ConfigureAwait(false))
                .Select(t => new BundleFeature(t.Id, t.Code, t.Name))];
            return Result<FieldBundle>.Success(new FieldBundle(view, c.ProtocolMd, c.TargetAssetKinds, c.RequiresPhoto, c.EndsOn, area, assets, features,
                c.TargetAssetKinds.Length > 0 ? c.TargetAssetKinds : AssetKinds.All));
        }, cancellationToken);

    /// <summary>
    /// A device's observations, each accepted or refused on its own; one sent before from the device
    /// is answered with the first one's id. Up to <see cref="MaxBatch"/> at a time.
    /// </summary>
    public Task<Result<IReadOnlyList<SyncResult>>> SyncAsync(UserId collector, string? deviceId, IReadOnlyList<ObservationInput> records, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(records);
            string? device = Optional(deviceId);
            if (device is null or { Length: > MaxDeviceId })
            {
                return Result<IReadOnlyList<SyncResult>>.Failure(Error.Validation("field.device", $"Say which device this is, in up to {MaxDeviceId} characters."));
            }

            if (records.Count is 0 or > MaxBatch)
            {
                return Result<IReadOnlyList<SyncResult>>.Failure(Error.Validation("field.batch", $"Send 1 to {MaxBatch} observations at a time."));
            }

            List<Guid> assignmentIds = [.. records.Select(r => r.AssignmentId).Distinct()];
            Dictionary<Guid, FieldAssignmentRecord> assignments = await db.FieldAssignments
                .Where(a => assignmentIds.Contains(a.Id) && a.CollectorUserId == collector.Value).ToDictionaryAsync(a => a.Id, ct).ConfigureAwait(false);
            List<Guid> campaignIds = [.. assignments.Values.Select(a => a.CampaignId).Distinct()];
            Dictionary<Guid, FieldCampaignRecord> campaigns = await db.FieldCampaigns.AsNoTracking()
                .Where(c => campaignIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
            HashSet<Guid> offered = [.. (await taxonomy.GetVocabularyAsync(AssetInventory.FeatureVocabulary, Locale.Default.Code, ct).ConfigureAwait(false)).Select(t => t.Id)];
            List<Guid> clientIds = [.. records.Select(r => r.ClientRecordId)];
            Dictionary<Guid, Guid> already = await db.FieldObservations.AsNoTracking()
                .Where(o => o.DeviceId == device && o.ClientRecordId != null && clientIds.Contains(o.ClientRecordId.Value))
                .ToDictionaryAsync(o => o.ClientRecordId!.Value, o => o.Id, ct).ConfigureAwait(false);
            string? consent = await ConsentProblemAsync(collector, false, ct).ConfigureAwait(false);

            DateTimeOffset now = clock.StoredNow();
            List<SyncResult> results = [];
            HashSet<Guid> started = [];
            foreach (ObservationInput r in records)
            {
                if (already.TryGetValue(r.ClientRecordId, out Guid first))
                {
                    results.Add(new SyncResult(r.ClientRecordId, first, FieldSyncOutcomes.Duplicate, null));
                    continue;
                }

                string? refused = consent;
                FieldAssignmentRecord? a = assignments.GetValueOrDefault(r.AssignmentId);
                FieldCampaignRecord? c = a is null ? null : campaigns.GetValueOrDefault(a.CampaignId);
                refused ??= a is null || c is null ? "field.no_assignment"
                    : c.Status != FieldCampaignStatuses.Active ? "field.campaign_not_active"
                    : !Syncing.Contains(a.State) ? "field.assignment_closed"
                    : null;
                refused ??= await RecordProblemAsync(r, c!, offered, now, ct).ConfigureAwait(false);
                if (refused is not null)
                {
                    results.Add(new SyncResult(r.ClientRecordId, null, FieldSyncOutcomes.Refused, refused));
                    continue;
                }

                FieldObservationRecord o = new()
                {
                    Id = UuidV7.NewId(),
                    TenantId = tenant.TenantId.Value,
                    CampaignId = c!.Id,
                    AssignmentId = a!.Id,
                    CollectorUserId = collector.Value,
                    AssetId = r.Kind == FieldObservationKinds.NewAsset ? null : r.AssetId,
                    ObservationKind = r.Kind!,
                    NameObserved = Optional(r.Name),
                    AssetKind = r.Kind == FieldObservationKinds.NewAsset ? Optional(r.AssetKind) : null,
                    Features = [.. (r.Features ?? []).Distinct()],
                    Note = Optional(r.Note),
                    Location = new Point(r.Longitude!.Value, r.Latitude!.Value) { SRID = 4326 },
                    AccuracyM = r.AccuracyM,
                    CapturedAt = r.CapturedAt!.Value.ToUniversalTime(),
                    DeviceId = device,
                    ClientRecordId = r.ClientRecordId,
                    ReceivedAt = now,
                    ReviewState = FieldReviewStates.Pending,
                };
                db.FieldObservations.Add(o);
                already[r.ClientRecordId] = o.Id;
                if (a.State == FieldAssignmentStates.Assigned)
                {
                    a.State = FieldAssignmentStates.InProgress;
                    a.StartedAt = now;
                }

                started.Add(a.Id);
                results.Add(new SyncResult(r.ClientRecordId, o.Id, FieldSyncOutcomes.Created, null));
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            int created = results.Count(x => x.Status == FieldSyncOutcomes.Created);
            if (created > 0)
            {
                await AuditAsync(Synced, [.. started], ct, ("created", created.ToString(CultureInfo.InvariantCulture)),
                    ("refused", results.Count(x => x.Status == FieldSyncOutcomes.Refused).ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            }

            return Result<IReadOnlyList<SyncResult>>.Success(results);
        }, cancellationToken);

    /// <summary>
    /// The photo for one of the collector's observations, once, while it waits for review: scanned,
    /// made again from its pixels (D123), and private. Needs media-capture consent from a young
    /// person's guardian where the guardian decides.
    /// </summary>
    public async Task<Result> AddPhotoAsync(UserId collector, Guid observationId, ReadOnlyMemory<byte> file, CancellationToken cancellationToken = default)
    {
        Result check = await db.InTransactionAsync(async ct =>
        {
            FieldObservationRecord? o = await db.FieldObservations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == observationId && x.CollectorUserId == collector.Value, ct).ConfigureAwait(false);
            if (o is null)
            {
                return Result.Failure(NoObservation());
            }

            if (o.PhotoMediaId is not null || o.ReviewState != FieldReviewStates.Pending)
            {
                return Result.Failure(Error.Conflict("field.photo_taken", "That observation has its photo, or has been reviewed."));
            }

            return await ConsentProblemAsync(collector, true, ct).ConfigureAwait(false) is { } refused
                ? Result.Failure(Error.Forbidden(refused, "A guardian's consent is needed first."))
                : Result.Success();
        }, cancellationToken).ConfigureAwait(false);
        if (!check.IsSuccess)
        {
            return check;
        }

        Result<StoredImage> stored = await media.AddImageAsync(file, AssetPhotoRules.Image, MediaVisibility.Private, collector, cancellationToken).ConfigureAwait(false);
        if (!stored.IsSuccess)
        {
            return Result.Failure(MediaRefusals.Or(stored.Error, AssetPhotoRules.NotAnImage));
        }

        int kept = await db.InTransactionAsync(async ct =>
        {
            Guid mediaId = stored.Value.MediaId;
            int changed = await db.FieldObservations
                .Where(o => o.Id == observationId && o.PhotoMediaId == null && o.ReviewState == FieldReviewStates.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(o => o.PhotoMediaId, mediaId), ct).ConfigureAwait(false);
            if (changed == 1)
            {
                await AuditAsync(PhotoAdded, [observationId], ct).ConfigureAwait(false);
            }

            return changed;
        }, cancellationToken).ConfigureAwait(false);
        if (kept == 0)
        {
            // Another upload, or a review, came first.
            await media.RemoveAsync(stored.Value.MediaId, collector, CancellationToken.None).ConfigureAwait(false);
            return Result.Failure(Error.Conflict("field.photo_taken", "That observation has its photo, or has been reviewed."));
        }

        return Result.Success();
    }

    /// <summary>The collector says an assignment is done: it waits for an organiser.</summary>
    public Task<Result> SubmitAsync(UserId collector, Guid assignmentId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            FieldAssignmentRecord? a = await db.FieldAssignments.FirstOrDefaultAsync(x => x.Id == assignmentId && x.CollectorUserId == collector.Value, ct).ConfigureAwait(false);
            if (a is null)
            {
                return Result.Failure(NoAssignment());
            }

            if (a.State is not (FieldAssignmentStates.InProgress or FieldAssignmentStates.Returned))
            {
                return Result.Failure(Error.Conflict("field.assignment_state", "Only an assignment with observations sent, or sent back, is submitted."));
            }

            a.State = FieldAssignmentStates.Submitted;
            a.SubmittedAt = clock.StoredNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Submitted, [a.Id], ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>The collector's own observations on an assignment, with how each was reviewed.</summary>
    public Task<Result<IReadOnlyList<ObservationView>>> MyObservationsAsync(UserId collector, Guid assignmentId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            if (!await db.FieldAssignments.AnyAsync(a => a.Id == assignmentId && a.CollectorUserId == collector.Value, ct).ConfigureAwait(false))
            {
                return Result<IReadOnlyList<ObservationView>>.Failure(NoAssignment());
            }

            List<FieldObservationRecord> rows = await db.FieldObservations.AsNoTracking().Where(o => o.AssignmentId == assignmentId)
                .OrderByDescending(o => o.CapturedAt).ToListAsync(ct).ConfigureAwait(false);
            return Result<IReadOnlyList<ObservationView>>.Success(await ObservationViewsAsync(rows, ct).ConfigureAwait(false));
        }, cancellationToken);

    // ---- supervisors ---------------------------------------------------------------------------

    /// <summary>The assignments someone supervises, the open ones first, with their observations.</summary>
    public Task<IReadOnlyList<SupervisedAssignment>> SupervisingAsync(UserId supervisor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<SupervisedAssignment>>(async ct =>
        {
            List<FieldAssignmentRecord> rows = await db.FieldAssignments.AsNoTracking().Where(a => a.SupervisorUserId == supervisor.Value)
                .OrderBy(a => a.State == FieldAssignmentStates.Accepted ? 1 : 0).ThenByDescending(a => a.AssignedAt).Take(100).ToListAsync(ct).ConfigureAwait(false);
            IReadOnlyList<AssignmentView> views = await ViewsAsync(rows, ct).ConfigureAwait(false);
            List<Guid> ids = [.. rows.Select(a => a.Id)];
            IReadOnlyList<ObservationView> observations = await ObservationViewsAsync(await db.FieldObservations.AsNoTracking()
                .Where(o => o.AssignmentId != null && ids.Contains(o.AssignmentId.Value)).OrderByDescending(o => o.CapturedAt).Take(2000).ToListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            return [.. views.Select(v => new SupervisedAssignment(v, [.. observations.Where(o => o.AssignmentId == v.Id)]))];
        }, cancellationToken);

    // ---- helpers -------------------------------------------------------------------------------

    /// <summary>Why someone can't collect for a campaign today: too young, or a guardian's consent missing.</summary>
    private async Task<Error?> CollectorProblemAsync(UserId collector, FieldCampaignRecord c, DateOnly today, CancellationToken ct)
    {
        if (await identity.GetLeastAgeOnAsync(collector, today, ct).ConfigureAwait(false) is not { } age || age < c.MinCollectorAge)
        {
            return Error.Validation("field.too_young", "The collector is younger than the campaign's minimum age, or their age isn't known.");
        }

        return await ConsentProblemAsync(collector, c.RequiresPhoto, ct).ConfigureAwait(false) is { } code
            ? Error.Validation(code, "A guardian decides for this young person, and hasn't consented.")
            : null;
    }

    /// <summary>
    /// For a young person whose guardian decides for them: the code of the consent missing, location
    /// use always and media capture when <paramref name="photos"/>; null when nothing is missing.
    /// </summary>
    private async Task<string?> ConsentProblemAsync(UserId collector, bool photos, CancellationToken ct)
    {
        if (!await identity.IsMinorAsync(collector, ct).ConfigureAwait(false))
        {
            return null;
        }

        ConsentBasis location = await identity.GetConsentBasisAsync(collector, ConsentScope.LocationUse, ct).ConfigureAwait(false);
        if (location.GuardianManaged && location.ConsentId is null)
        {
            return "field.no_location_consent";
        }

        if (!photos)
        {
            return null;
        }

        ConsentBasis capture = await identity.GetConsentBasisAsync(collector, ConsentScope.MediaCapture, ct).ConfigureAwait(false);
        return capture.GuardianManaged && capture.ConsentId is null ? "field.no_media_consent" : null;
    }

    /// <summary>An organiser, or an adult with an organisation's staff role there holding every clearance the county requires.</summary>
    private async Task<bool> CanSuperviseAsync(UserId supervisor, CancellationToken ct)
    {
        if (await identity.IsMinorAsync(supervisor, ct).ConfigureAwait(false))
        {
            return false;
        }

        if ((await identity.GetUsersWithPermissionAsync(ReviewPermission, ct).ConfigureAwait(false)).Contains(supervisor.Value))
        {
            return true;
        }

        List<(Guid, Guid)> staff = [.. (await directory.GetMembershipsAsync(supervisor, ct).ConfigureAwait(false))
            .Where(m => m.OrgRole is "owner" or "admin" or "staff").Select(m => (supervisor.Value, m.OrganisationId.Value))];
        return staff.Count > 0 && (await clearances.ClearedAsync(staff, ct).ConfigureAwait(false)).Contains(supervisor.Value);
    }

    /// <summary>The code of what's wrong with one observation, or null.</summary>
    private async Task<string?> RecordProblemAsync(ObservationInput r, FieldCampaignRecord c, HashSet<Guid> offered, DateTimeOffset now, CancellationToken ct)
    {
        if (!FieldObservationKinds.All.Contains(r.Kind, StringComparer.Ordinal))
        {
            return "field.kind";
        }

        if (r.Latitude is not (>= -90 and <= 90) || r.Longitude is not (>= -180 and <= 180) || r.AccuracyM is < 0 or > 99999)
        {
            return "field.location";
        }

        if (r.CapturedAt is not { } at || at > now + ClockSlack || DateOnly.FromDateTime(at.UtcDateTime) < c.StartsOn.AddDays(-1))
        {
            return "field.captured_at";
        }

        if (Optional(r.Name) is { Length: > MaxObservedName } || Optional(r.Note) is { Length: > MaxNote })
        {
            return "field.text";
        }

        if ((r.Features ?? []).Any(f => !offered.Contains(f)))
        {
            return "field.feature";
        }

        if (r.Kind == FieldObservationKinds.NewAsset)
        {
            string? kind = Optional(r.AssetKind);
            if (kind is null || !AssetKinds.All.Contains(kind, StringComparer.Ordinal) || (c.TargetAssetKinds.Length > 0 && !c.TargetAssetKinds.Contains(kind)))
            {
                return "field.asset_kind";
            }

            return Optional(r.Name) is null ? "field.name" : null;
        }

        return r.AssetId is { } asset && await db.Assets.AnyAsync(x => x.Id == asset && (x.Status == AssetStatuses.Verified || x.Status == AssetStatuses.Proposed), ct).ConfigureAwait(false)
            ? null
            : "field.asset";
    }

    /// <summary>What accepting an observation does to the inventory; an error when it can't be applied.</summary>
    private async Task<Error?> ApplyAsync(FieldObservationRecord o, UserId actor, DateTimeOffset now, CancellationToken ct)
    {
        AssetRecord? asset;
        if (o.ObservationKind == FieldObservationKinds.NewAsset)
        {
            asset = new AssetRecord
            {
                Id = UuidV7.NewId(),
                TenantId = tenant.TenantId.Value,
                AssetKind = o.AssetKind!,
                Name = o.NameObserved!,
                Location = o.Location,
                NeighbourhoodId = await geography.GetNeighbourhoodAtAsync(o.Location.X, o.Location.Y, ct).ConfigureAwait(false),
                Status = AssetStatuses.Proposed,
                Confidence = "single_observation",
                Source = AssetSources.FieldCollection,
                SourceRef = o.Id.ToString("N"),
                FirstObservedAt = o.CapturedAt,
                LastObservedAt = o.CapturedAt,
                CreatedBy = o.CollectorUserId,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Assets.Add(asset);
            o.AssetId = asset.Id;
        }
        else
        {
            asset = o.AssetId is { } id ? await db.Assets.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false) : null;
            if (asset is null || asset.Status is not (AssetStatuses.Verified or AssetStatuses.Proposed))
            {
                return Error.Conflict("field.asset_gone", "The asset it's about has been merged, rejected or closed; reject it or mark it for a follow-up.");
            }

            asset.FirstObservedAt = asset.FirstObservedAt is { } f && f < o.CapturedAt ? f : o.CapturedAt;
            asset.LastObservedAt = asset.LastObservedAt is { } l && l > o.CapturedAt ? l : o.CapturedAt;
            asset.UpdatedAt = now;
            if (o.ObservationKind == FieldObservationKinds.AssetClosed)
            {
                asset.Status = AssetStatuses.Closed;
                asset.ClosedAt = now;
                asset.VerifiedAt = null;
                asset.VerifiedBy = null;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        if (o.ObservationKind != FieldObservationKinds.AssetClosed)
        {
            Guid assetId = asset.Id;
            List<Guid> has = await db.AssetFeatures.Where(x => x.AssetId == assetId).Select(x => x.TermId).ToListAsync(ct).ConfigureAwait(false);
            db.AssetFeatures.AddRange(o.Features.Where(t => !has.Contains(t)).Select(t => new AssetFeatureRecord { AssetId = assetId, TermId = t, ValueBool = true, ObservedAt = o.CapturedAt }));

            // Corroborated once two collectors have been accepted as seeing it; an organiser's word stands above both.
            List<Guid> others = await db.FieldObservations.AsNoTracking()
                .Where(x => x.AssetId == assetId && x.Id != o.Id && x.ReviewState == FieldReviewStates.Accepted && x.ObservationKind != FieldObservationKinds.AssetClosed)
                .Select(x => x.CollectorUserId).Distinct().ToListAsync(ct).ConfigureAwait(false);
            int seen = others.Append(o.CollectorUserId).Distinct().Count();
            if (asset.Confidence != AssetConfidence.Authoritative)
            {
                asset.Confidence = seen >= 2 ? "corroborated" : asset.Confidence == AssetConfidence.Unverified ? "single_observation" : asset.Confidence;
            }
        }

        if (o.PhotoMediaId is { } photo)
        {
            // To the asset's photos, waiting for their own review (D137): a collector's photo is never shown unreviewed.
            db.AssetPhotos.Add(new AssetPhotoRecord
            {
                Id = UuidV7.NewId(),
                AssetId = asset.Id,
                MediaId = photo,
                ReviewState = AssetPhotoStates.Pending,
                TakenAt = o.CapturedAt,
                UploadedBy = o.CollectorUserId,
                CreatedAt = now,
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    private Task<Result> MoveAssignmentAsync(Guid assignmentId, string action, Action<FieldAssignmentRecord> change, CancellationToken cancellationToken) =>
        db.InTransactionAsync(async ct =>
        {
            FieldAssignmentRecord? a = await db.FieldAssignments.FirstOrDefaultAsync(x => x.Id == assignmentId, ct).ConfigureAwait(false);
            if (a is null)
            {
                return Result.Failure(NoAssignment());
            }

            if (a.State != FieldAssignmentStates.Submitted)
            {
                return Result.Failure(Error.Conflict("field.assignment_state", "Only a submitted assignment is accepted or sent back."));
            }

            change(a);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(action, [a.Id], ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    private async Task<IReadOnlyList<AssignmentView>> ViewsAsync(IReadOnlyList<FieldAssignmentRecord> rows, CancellationToken ct)
    {
        List<Guid> ids = [.. rows.Select(a => a.Id)];
        List<Guid> campaignIds = [.. rows.Select(a => a.CampaignId).Distinct()];
        Dictionary<Guid, FieldCampaignRecord> campaigns = await db.FieldCampaigns.AsNoTracking().Where(c => campaignIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var counts = await db.FieldObservations.AsNoTracking().Where(o => o.AssignmentId != null && ids.Contains(o.AssignmentId.Value))
            .GroupBy(o => o.AssignmentId!.Value)
            .Select(g => new { g.Key, All = g.Count(), Pending = g.Count(o => o.ReviewState == FieldReviewStates.Pending) })
            .ToDictionaryAsync(g => g.Key, ct).ConfigureAwait(false);
        return [.. rows.Select(a => new AssignmentView(a.Id, a.CampaignId, campaigns[a.CampaignId].Name, campaigns[a.CampaignId].Status, a.CollectorUserId, a.SupervisorUserId,
            a.NeighbourhoodId, a.State, a.AssignedAt, a.SubmittedAt, a.CompletedAt, a.ReviewNote,
            counts.TryGetValue(a.Id, out var n) ? n.All : 0, counts.TryGetValue(a.Id, out var p) ? p.Pending : 0))];
    }

    private async Task<IReadOnlyList<ObservationView>> ObservationViewsAsync(IReadOnlyList<FieldObservationRecord> rows, CancellationToken ct)
    {
        List<Guid> campaignIds = [.. rows.Select(o => o.CampaignId).Distinct()];
        Dictionary<Guid, string> campaigns = await db.FieldCampaigns.AsNoTracking().Where(c => campaignIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct).ConfigureAwait(false);
        List<Guid> assignmentIds = [.. rows.Where(o => o.AssignmentId != null).Select(o => o.AssignmentId!.Value).Distinct()];
        Dictionary<Guid, Guid?> areas = await db.FieldAssignments.AsNoTracking().Where(a => assignmentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.NeighbourhoodId, ct).ConfigureAwait(false);
        List<Guid> assetIds = [.. rows.Where(o => o.AssetId != null).Select(o => o.AssetId!.Value).Distinct()];
        Dictionary<Guid, string> assets = await db.Assets.AsNoTracking().Where(a => assetIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name, ct).ConfigureAwait(false);
        List<ObservationView> views = [];
        foreach (FieldObservationRecord o in rows)
        {
            Guid? area = o.AssignmentId is { } aid ? areas.GetValueOrDefault(aid) : null;
            Guid? at = await geography.GetNeighbourhoodAtAsync(o.Location.X, o.Location.Y, ct).ConfigureAwait(false);
            views.Add(new ObservationView(o.Id, o.AssignmentId, campaigns.GetValueOrDefault(o.CampaignId, ""), area, o.ObservationKind, o.AssetId,
                o.AssetId is { } asset ? assets.GetValueOrDefault(asset) : null, o.AssetKind, o.NameObserved, o.Features, o.Note, o.Location.Y, o.Location.X,
                o.AccuracyM, o.CapturedAt, o.ReceivedAt, o.PhotoMediaId is not null, o.ReviewState, o.ReviewNote, area is not null && at != area));
        }

        return views;
    }

    private Task AuditAsync(string action, IReadOnlyCollection<Guid> subjects, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = action.Contains("observation", StringComparison.Ordinal) || action.EndsWith("photo_added", StringComparison.Ordinal)
                ? "field_observation"
                : action.Contains("campaign", StringComparison.Ordinal) ? "field_campaign" : "field_assignment",
            SubjectIds = subjects,
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static string? Optional(string? text) => text?.Trim() is { Length: > 0 } t ? t : null;

    private static Error NoCampaign() => Error.NotFound("field.no_campaign", "There's no such campaign.");

    private static Error NoAssignment() => Error.NotFound("field.no_assignment", "There's no such assignment of yours.");

    private static Error NoObservation() => Error.NotFound("field.no_observation", "There's no such observation.");
}

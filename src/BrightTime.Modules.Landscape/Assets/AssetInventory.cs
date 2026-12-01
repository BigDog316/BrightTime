using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Landscape.Contracts;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;

namespace BrightTime.Modules.Landscape.Assets;

/// <summary>An asset as an organiser writes it (D137). The neighbourhood is worked out from the coordinates.</summary>
public sealed record AssetInput(
    string? Kind,
    string? Name,
    string? Address,
    string? Locality,
    string? PostalCode,
    double? Latitude,
    double? Longitude,
    string? Phone,
    string? Website);

/// <summary>What the organisers' list filters by; null is any.</summary>
public sealed record AssetFilter(string? Kind = null, string? Status = null, Guid? NeighbourhoodId = null, string? Text = null);

/// <summary>An asset in the organisers' list.</summary>
public sealed record AssetRow(
    Guid Id,
    string Kind,
    string Name,
    string? Locality,
    Guid? NeighbourhoodId,
    string Status,
    string Source,
    DateTimeOffset CreatedAt,
    int PendingPhotos);

/// <summary>One of an asset's photos: pending until an organiser approves it.</summary>
public sealed record AssetPhotoView(Guid Id, Guid MediaId, string? Caption, string ReviewState, DateTimeOffset CreatedAt);

/// <summary>An asset with its features, photos and merges, as organisers see it.</summary>
public sealed record AssetView(
    Guid Id,
    string Kind,
    string Name,
    string? Address,
    string? Locality,
    string? PostalCode,
    double Latitude,
    double Longitude,
    Guid? NeighbourhoodId,
    string? Phone,
    string? Website,
    string Status,
    string Confidence,
    string Source,
    string? SourceRef,
    DateTimeOffset? VerifiedAt,
    DateTimeOffset? ClosedAt,
    string? ReviewNote,
    DateTimeOffset CreatedAt,
    IReadOnlyList<Guid> Features,
    IReadOnlyList<AssetPhotoView> Photos,
    Guid? MergedInto,
    IReadOnlyList<Guid> MergedFrom);

/// <summary>An asset near another that may be the same place: by name, or the same kind very close.</summary>
public sealed record DuplicateCandidate(Guid Id, string Kind, string Name, string Status, int DistanceMetres);

/// <summary>A photo waiting for an organiser's review.</summary>
public sealed record PhotoToReview(Guid Id, Guid AssetId, string AssetName, string? Caption, DateTimeOffset CreatedAt);

/// <summary>A verified asset, as anyone sees it: its approved photos are public media.</summary>
public sealed record PublicAsset(
    Guid Id,
    string Kind,
    string Name,
    string? Address,
    string? Locality,
    string? PostalCode,
    double Latitude,
    double Longitude,
    Guid? NeighbourhoodId,
    string? Phone,
    string? Website,
    IReadOnlyList<Guid> Features,
    IReadOnlyList<Guid> Photos);

/// <summary>A line of an import refused, and why (the <c>error.assets.*</c> code).</summary>
public sealed record ImportProblem(int Line, string Code);

/// <summary>What an import added, skipped as already there, and refused.</summary>
public sealed record ImportResult(int Added, int Skipped, IReadOnlyList<ImportProblem> Problems);

/// <summary>The rules for an asset's photo (D137): a photo of a place, as a listing's are (D105).</summary>
public static class AssetPhotoRules
{
    public const int MaxBytes = 5 * 1024 * 1024;
    public const int MinSide = 480;
    public const int MaxSide = 8000;
    public const int MaxCaption = 300;

    public static readonly ImageRules Image = new(MaxBytes, MinSide, MinSide, MaxSide);

    public static Error NotAnImage { get; } =
        Error.Validation("assets.photo_image", "Choose a PNG or JPEG photo of up to 5 MB, at least 480 pixels on each side.");
}

/// <summary>
/// The county's asset inventory (M7, D137): the parks, libraries, rec centres, pools and other places
/// young people can use. The county's organisers enter them, or import a CSV of open data; each is
/// proposed until an organiser verifies it, and only verified ones are shown to anyone else. An
/// asset is in the neighbourhood whose boundary covers its coordinates.
/// </summary>
/// <remarks>
/// <para>
/// Organisers find likely duplicates (a similar name within 150 metres, or the same kind within 30)
/// and merge one into another: its features and photos move to the one kept, and it's marked a
/// duplicate. Rejected and closed assets are kept, with the organiser's note.
/// </para>
/// <para>
/// Photos are private until an organiser approves one, and rejected if they show identifiable
/// people (plan/07); a rejected photo is removed with its bytes. Any organiser may review, their own
/// uploads too, since a county may have one. The caller checks <c>assets.manage</c>.
/// </para>
/// </remarks>
public sealed class AssetInventory(
    LandscapeDbContext db,
    ITenantContext tenant,
    AuditTrail audit,
    IClock clock,
    IGeographyQueries geography,
    ITaxonomyQueries taxonomy,
    IMediaLibrary media)
{
    public const string Saved = "landscape.asset.saved";
    public const string FeaturesSet = "landscape.asset.features_set";
    public const string Verified = "landscape.asset.verified";
    public const string Rejected = "landscape.asset.rejected";
    public const string Closed = "landscape.asset.closed";
    public const string Merged = "landscape.asset.merged";
    public const string Imported = "landscape.asset.imported";
    public const string PhotoAdded = "landscape.asset_photo.added";
    public const string PhotoApproved = "landscape.asset_photo.approved";
    public const string PhotoRejected = "landscape.asset_photo.rejected";

    public const string FeatureVocabulary = "asset_feature";
    public const int MaxName = 200;
    public const int MaxAddress = 200;
    public const int MaxLocality = 100;
    public const int MaxPostalCode = 20;
    public const int MaxPhone = 40;
    public const int MaxWebsite = 500;
    public const int MaxNote = 1000;
    public const int MaxImportRows = 2000;
    public const int MaxListed = 500;
    public const int DuplicateNameMetres = 150;
    public const int DuplicateKindMetres = 30;

    private static readonly string[] Live = [AssetStatuses.Proposed, AssetStatuses.Verified];

    /// <summary>The columns an import's header must name.</summary>
    private static readonly string[] Required = ["kind", "name", "latitude", "longitude"];

    // ---- the organisers' --------------------------------------------------------------------

    /// <summary>Assets matching the filter: those waiting for review first, oldest first, then the rest by name.</summary>
    public Task<IReadOnlyList<AssetRow>> ListAsync(AssetFilter filter, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<AssetRow>>(async ct =>
        {
            ArgumentNullException.ThrowIfNull(filter);
            IQueryable<AssetRecord> q = db.Assets.AsNoTracking();
            if (Optional(filter.Kind) is { } kind)
            {
                q = q.Where(a => a.AssetKind == kind);
            }

            if (Optional(filter.Status) is { } status)
            {
                q = q.Where(a => a.Status == status);
            }

            if (filter.NeighbourhoodId is { } hood)
            {
                q = q.Where(a => a.NeighbourhoodId == hood);
            }

            if (Optional(filter.Text) is { } text)
            {
                string like = "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
                q = q.Where(a => EF.Functions.ILike(a.Name, like) || (a.Locality != null && EF.Functions.ILike(a.Locality, like)));
            }

            List<AssetRecord> rows = await q.OrderBy(a => a.Status == AssetStatuses.Proposed ? 0 : 1)
                .ThenBy(a => a.Status == AssetStatuses.Proposed ? a.CreatedAt : DateTimeOffset.MinValue)
                .ThenBy(a => a.Name).ThenBy(a => a.Id)
                .Take(MaxListed).ToListAsync(ct).ConfigureAwait(false);
            List<Guid> ids = [.. rows.Select(a => a.Id)];
            Dictionary<Guid, int> pending = await db.AssetPhotos.AsNoTracking().Where(p => ids.Contains(p.AssetId) && p.ReviewState == AssetPhotoStates.Pending)
                .GroupBy(p => p.AssetId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct).ConfigureAwait(false);
            return [.. rows.Select(a => new AssetRow(a.Id, a.AssetKind, a.Name, a.Locality, a.NeighbourhoodId, a.Status, a.Source, a.CreatedAt, pending.GetValueOrDefault(a.Id)))];
        }, cancellationToken);

    /// <summary>One asset, in any state.</summary>
    public Task<AssetView?> GetAsync(Guid assetId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            AssetRecord? a = await db.Assets.AsNoTracking().FirstOrDefaultAsync(x => x.Id == assetId, ct).ConfigureAwait(false);
            if (a is null)
            {
                return null;
            }

            List<Guid> features = await db.AssetFeatures.AsNoTracking().Where(f => f.AssetId == assetId).Select(f => f.TermId).ToListAsync(ct).ConfigureAwait(false);
            List<AssetPhotoView> photos = await db.AssetPhotos.AsNoTracking().Where(p => p.AssetId == assetId).OrderBy(p => p.CreatedAt).ThenBy(p => p.Id)
                .Select(p => new AssetPhotoView(p.Id, p.MediaId, p.Caption, p.ReviewState, p.CreatedAt)).ToListAsync(ct).ConfigureAwait(false);
            Guid? into = await db.AssetMerges.AsNoTracking().Where(m => m.MergedAssetId == assetId).Select(m => (Guid?)m.KeptAssetId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            List<Guid> from = await db.AssetMerges.AsNoTracking().Where(m => m.KeptAssetId == assetId).OrderBy(m => m.MergedAt).Select(m => m.MergedAssetId).ToListAsync(ct).ConfigureAwait(false);
            return (AssetView?)new AssetView(a.Id, a.AssetKind, a.Name, a.AddressLine1, a.Locality, a.PostalCode, a.Location.Y, a.Location.X, a.NeighbourhoodId,
                a.Phone, a.WebsiteUrl, a.Status, a.Confidence, a.Source, a.SourceRef, a.VerifiedAt, a.ClosedAt, a.ReviewNote, a.CreatedAt, features, photos, into, from);
        }, cancellationToken);

    /// <summary>Enters a new asset, proposed, or changes one. A duplicate stays as it was merged.</summary>
    public Task<Result<Guid>> SaveAsync(Guid? assetId, AssetInput input, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(input);
            if (Check(input) is { } invalid)
            {
                return Result<Guid>.Failure(invalid);
            }

            AssetRecord? a = null;
            if (assetId is { } id)
            {
                a = await db.Assets.FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
                if (a is null)
                {
                    return Result<Guid>.Failure(NoAsset());
                }

                if (a.Status == AssetStatuses.Duplicate)
                {
                    return Result<Guid>.Failure(Error.Conflict("assets.duplicate", "This asset was merged into another; change that one."));
                }
            }

            DateTimeOffset now = clock.StoredNow();
            if (a is null)
            {
                a = New(AssetSources.OrganiserEntry, null, actor, now);
                db.Assets.Add(a);
            }

            await ApplyAsync(a, input, ct).ConfigureAwait(false);
            a.UpdatedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Saved, [a.Id], ct, ("kind", a.AssetKind)).ConfigureAwait(false);
            return Result<Guid>.Success(a.Id);
        }, cancellationToken);

    /// <summary>The features an asset has, from the <c>asset_feature</c> vocabulary, replacing what it had.</summary>
    public Task<Result> SetFeaturesAsync(Guid assetId, IReadOnlyCollection<Guid> termIds, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(termIds);
            if (!await db.Assets.AnyAsync(a => a.Id == assetId && a.Status != AssetStatuses.Duplicate, ct).ConfigureAwait(false))
            {
                return Result.Failure(NoAsset());
            }

            HashSet<Guid> offered = [.. (await taxonomy.GetVocabularyAsync(FeatureVocabulary, Locale.Default.Code, ct).ConfigureAwait(false)).Select(t => t.Id)];
            if (termIds.Any(t => !offered.Contains(t)))
            {
                return Result.Failure(Error.Validation("assets.feature", "Choose features from the county's list."));
            }

            await db.AssetFeatures.Where(f => f.AssetId == assetId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            DateTimeOffset now = clock.StoredNow();
            db.AssetFeatures.AddRange(termIds.Distinct().Select(t => new AssetFeatureRecord { AssetId = assetId, TermId = t, ValueBool = true, ObservedAt = now }));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(FeaturesSet, [assetId], ct, ("features", termIds.Count.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>Verifies a proposed or rejected asset: anyone sees it from now on.</summary>
    public Task<Result> VerifyAsync(Guid assetId, UserId actor, CancellationToken cancellationToken = default) =>
        MoveAsync(assetId, [AssetStatuses.Proposed, AssetStatuses.Rejected], Verified, a =>
        {
            a.Status = AssetStatuses.Verified;
            a.Confidence = AssetConfidence.Authoritative;
            a.VerifiedBy = actor.Value;
            a.VerifiedAt = clock.StoredNow();
            a.ReviewNote = null;
        }, cancellationToken);

    /// <summary>Rejects a proposed asset, with a note; it's kept.</summary>
    public Task<Result> RejectAsync(Guid assetId, string? note, CancellationToken cancellationToken = default)
    {
        string? why = Optional(note);
        return why is null or { Length: > MaxNote }
            ? Task.FromResult(Result.Failure(Error.Validation("assets.note", $"Say why, in up to {MaxNote} characters.")))
            : MoveAsync(assetId, [AssetStatuses.Proposed], Rejected, a =>
            {
                a.Status = AssetStatuses.Rejected;
                a.ReviewNote = why;
            }, cancellationToken);
    }

    /// <summary>Marks a verified asset closed: it's no longer shown.</summary>
    public Task<Result> CloseAsync(Guid assetId, CancellationToken cancellationToken = default) =>
        MoveAsync(assetId, [AssetStatuses.Verified], Closed, a =>
        {
            a.Status = AssetStatuses.Closed;
            a.VerifiedAt = null;
            a.VerifiedBy = null;
            a.ClosedAt = clock.StoredNow();
        }, cancellationToken);

    /// <summary>Likely duplicates of an asset, nearest first.</summary>
    public Task<IReadOnlyList<DuplicateCandidate>> DuplicatesAsync(Guid assetId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<DuplicateCandidate>>(async ct =>
            await db.Database.SqlQuery<DuplicateCandidate>(
                    $"""
                     select o.id as "Id", o.asset_kind as "Kind", o.name as "Name", o.status as "Status",
                            round(st_distance(o.location, a.location))::int as "DistanceMetres"
                       from landscape.asset a
                       join landscape.asset o on o.tenant_id = a.tenant_id and o.id <> a.id and o.status in ('proposed','verified')
                      where a.id = {assetId}
                        and (st_dwithin(o.location, a.location, {DuplicateNameMetres}) and similarity(o.name, a.name) >= 0.3
                             or st_dwithin(o.location, a.location, {DuplicateKindMetres}) and o.asset_kind = a.asset_kind)
                      order by 5, o.id
                      limit 20
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    /// <summary>
    /// Merges one asset into another: its features and photos move to the one kept, the kept one's
    /// last observation is the later of the two, and it's marked a duplicate.
    /// </summary>
    public Task<Result> MergeAsync(Guid mergedId, Guid keptId, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            if (mergedId == keptId)
            {
                return Result.Failure(Error.Validation("assets.merge_self", "Choose another asset to keep."));
            }

            AssetRecord? merged = await db.Assets.FirstOrDefaultAsync(a => a.Id == mergedId, ct).ConfigureAwait(false);
            AssetRecord? kept = await db.Assets.FirstOrDefaultAsync(a => a.Id == keptId, ct).ConfigureAwait(false);
            if (merged is null || kept is null)
            {
                return Result.Failure(NoAsset());
            }

            if (!Live.Contains(merged.Status) || !Live.Contains(kept.Status))
            {
                return Result.Failure(Error.Conflict("assets.merge_state", "Only proposed or verified assets are merged."));
            }

            List<Guid> keptTerms = await db.AssetFeatures.Where(f => f.AssetId == keptId).Select(f => f.TermId).ToListAsync(ct).ConfigureAwait(false);
            List<AssetFeatureRecord> moving = await db.AssetFeatures.Where(f => f.AssetId == mergedId && !keptTerms.Contains(f.TermId)).ToListAsync(ct).ConfigureAwait(false);
            db.AssetFeatures.AddRange(moving.Select(f => new AssetFeatureRecord
            {
                AssetId = keptId,
                TermId = f.TermId,
                ValueText = f.ValueText,
                ValueBool = f.ValueBool,
                ValueNumber = f.ValueNumber,
                ObservedAt = f.ObservedAt,
            }));
            await db.AssetFeatures.Where(f => f.AssetId == mergedId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.AssetPhotos.Where(p => p.AssetId == mergedId).ExecuteUpdateAsync(u => u.SetProperty(p => p.AssetId, keptId), ct).ConfigureAwait(false);

            DateTimeOffset now = clock.StoredNow();
            kept.LastObservedAt = Later(kept.LastObservedAt, merged.LastObservedAt);
            kept.FirstObservedAt = Earlier(kept.FirstObservedAt, merged.FirstObservedAt);
            kept.UpdatedAt = now;
            merged.Status = AssetStatuses.Duplicate;
            merged.VerifiedAt = null;
            merged.VerifiedBy = null;
            merged.UpdatedAt = now;
            db.AssetMerges.Add(new AssetMergeRecord
            {
                Id = UuidV7.NewId(),
                TenantId = tenant.TenantId.Value,
                KeptAssetId = keptId,
                MergedAssetId = mergedId,
                MergedBy = actor.Value,
                MergedAt = now,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Merged, [mergedId, keptId], ct, ("kept", keptId.ToString())).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>
    /// Imports a CSV of open data: a header naming the columns (<c>kind</c>, <c>name</c>,
    /// <c>latitude</c> and <c>longitude</c> needed; <c>address</c>, <c>locality</c>,
    /// <c>postal_code</c>, <c>phone</c>, <c>website</c> and <c>source_ref</c> if there are), then up
    /// to <see cref="MaxImportRows"/> rows. Each good row is added, proposed; one whose
    /// <c>source_ref</c> was imported before is skipped, so importing again adds only the new.
    /// </summary>
    public Task<Result<ImportResult>> ImportAsync(string csv, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            IReadOnlyList<IReadOnlyList<string>> lines = AssetCsv.Parse(csv ?? "");
            if (lines.Count < 2)
            {
                return Result<ImportResult>.Failure(Error.Validation("assets.import_empty", "The file needs a header row and at least one asset."));
            }

            if (lines.Count - 1 > MaxImportRows)
            {
                return Result<ImportResult>.Failure(Error.Validation("assets.import_size", $"Import up to {MaxImportRows} assets at a time."));
            }

            Dictionary<string, int> columns = lines[0].Select((h, i) => (Name: h.Trim().ToLowerInvariant(), i))
                .GroupBy(c => c.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
            if (!Required.All(columns.ContainsKey))
            {
                return Result<ImportResult>.Failure(Error.Validation("assets.import_header", "The header needs kind, name, latitude and longitude."));
            }

            HashSet<string> known = [.. await db.Assets.AsNoTracking().Where(a => a.Source == AssetSources.OpenData && a.SourceRef != null)
                .Select(a => a.SourceRef!).ToListAsync(ct).ConfigureAwait(false)];
            DateTimeOffset now = clock.StoredNow();
            int added = 0;
            int skipped = 0;
            List<ImportProblem> problems = [];
            for (int i = 1; i < lines.Count; i++)
            {
                IReadOnlyList<string> row = lines[i];
                string? Cell(string name) => columns.TryGetValue(name, out int at) && at < row.Count ? Optional(row[at]) : null;
                string? reference = Cell("source_ref");
                if (reference is { Length: > 200 })
                {
                    problems.Add(new ImportProblem(i + 1, "assets.import_reference"));
                    continue;
                }

                if (reference is not null && !known.Add(reference))
                {
                    skipped++;
                    continue;
                }

                AssetInput input = new(Cell("kind"), Cell("name"), Cell("address"), Cell("locality"), Cell("postal_code"),
                    Number(Cell("latitude")), Number(Cell("longitude")), Cell("phone"), Cell("website"));
                if (Check(input) is { } invalid)
                {
                    problems.Add(new ImportProblem(i + 1, invalid.Code));
                    continue;
                }

                AssetRecord a = New(AssetSources.OpenData, reference, actor, now);
                await ApplyAsync(a, input, ct).ConfigureAwait(false);
                db.Assets.Add(a);
                added++;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(Imported, [], ct, ("added", added.ToString(CultureInfo.InvariantCulture)), ("skipped", skipped.ToString(CultureInfo.InvariantCulture)),
                ("refused", problems.Count.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            return Result<ImportResult>.Success(new ImportResult(added, skipped, problems));
        }, cancellationToken);

    // ---- photos -----------------------------------------------------------------------------

    /// <summary>Adds a photo of an asset, private and waiting for review. The upload is scanned and made again from its pixels (D123).</summary>
    public async Task<Result<Guid>> AddPhotoAsync(Guid assetId, ReadOnlyMemory<byte> file, string? caption, UserId actor, CancellationToken cancellationToken = default)
    {
        string? words = Optional(caption);
        if (words is { Length: > AssetPhotoRules.MaxCaption })
        {
            return Result<Guid>.Failure(Error.Validation("assets.photo_caption", $"A caption of up to {AssetPhotoRules.MaxCaption} characters."));
        }

        if (!await db.InTransactionAsync(ct => db.Assets.AnyAsync(a => a.Id == assetId && a.Status != AssetStatuses.Duplicate, ct), cancellationToken).ConfigureAwait(false))
        {
            return Result<Guid>.Failure(NoAsset());
        }

        Result<StoredImage> stored = await media.AddImageAsync(file, AssetPhotoRules.Image, MediaVisibility.Private, actor, cancellationToken).ConfigureAwait(false);
        if (!stored.IsSuccess)
        {
            return Result<Guid>.Failure(MediaRefusals.Or(stored.Error, AssetPhotoRules.NotAnImage));
        }

        try
        {
            return await db.InTransactionAsync(async ct =>
            {
                AssetPhotoRecord photo = new()
                {
                    Id = UuidV7.NewId(),
                    AssetId = assetId,
                    MediaId = stored.Value.MediaId,
                    Caption = words,
                    ReviewState = AssetPhotoStates.Pending,
                    UploadedBy = actor.Value,
                    CreatedAt = clock.StoredNow(),
                };
                db.AssetPhotos.Add(photo);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await AuditAsync(PhotoAdded, [assetId, photo.Id], ct).ConfigureAwait(false);
                return Result<Guid>.Success(photo.Id);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await media.RemoveAsync(stored.Value.MediaId, actor, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Photos waiting for review, the longest waiting first.</summary>
    public Task<IReadOnlyList<PhotoToReview>> PhotosToReviewAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<PhotoToReview>>(async ct =>
            await (from p in db.AssetPhotos.AsNoTracking()
                   join a in db.Assets.AsNoTracking() on p.AssetId equals a.Id
                   where p.ReviewState == AssetPhotoStates.Pending
                   orderby p.CreatedAt, p.Id
                   select new PhotoToReview(p.Id, a.Id, a.Name, p.Caption, p.CreatedAt)).Take(MaxListed).ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    /// <summary>A photo's bytes for an organiser, approved or not; null when there's no such photo.</summary>
    public async Task<MediaFile?> PhotoForReviewAsync(Guid photoId, CancellationToken cancellationToken = default)
    {
        Guid? mediaId = await db.InTransactionAsync(ct => db.AssetPhotos.AsNoTracking().Where(p => p.Id == photoId).Select(p => (Guid?)p.MediaId).FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        return mediaId is { } id ? await media.GetAsync(id, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <summary>Approves a photo: it's public from now on, with its smaller copies.</summary>
    public async Task<Result> ApprovePhotoAsync(Guid photoId, UserId actor, CancellationToken cancellationToken = default)
    {
        Result<Guid> approved = await db.InTransactionAsync(async ct =>
        {
            AssetPhotoRecord? photo = await db.AssetPhotos.FirstOrDefaultAsync(p => p.Id == photoId, ct).ConfigureAwait(false);
            if (photo is null)
            {
                return Result<Guid>.Failure(NoPhoto());
            }

            if (photo.ReviewState != AssetPhotoStates.Pending)
            {
                return Result<Guid>.Failure(Error.Conflict("assets.photo_reviewed", "That photo has been reviewed."));
            }

            photo.ReviewState = AssetPhotoStates.Approved;
            photo.ReviewedBy = actor.Value;
            photo.ReviewedAt = clock.StoredNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(PhotoApproved, [photo.AssetId, photo.Id], ct).ConfigureAwait(false);
            return Result<Guid>.Success(photo.MediaId);
        }, cancellationToken).ConfigureAwait(false);
        if (!approved.IsSuccess)
        {
            return Result.Failure(approved.Error!);
        }

        await media.MakePublicAsync(approved.Value, actor, cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>Rejects a photo, with the reason: it's removed, with its bytes, and the reason is audited.</summary>
    public async Task<Result> RejectPhotoAsync(Guid photoId, string? reason, UserId actor, CancellationToken cancellationToken = default)
    {
        string? why = Optional(reason);
        if (why is null or { Length: > MaxNote })
        {
            return Result.Failure(Error.Validation("assets.note", $"Say why, in up to {MaxNote} characters."));
        }

        Result<Guid> removed = await db.InTransactionAsync(async ct =>
        {
            AssetPhotoRecord? photo = await db.AssetPhotos.FirstOrDefaultAsync(p => p.Id == photoId, ct).ConfigureAwait(false);
            if (photo is null)
            {
                return Result<Guid>.Failure(NoPhoto());
            }

            db.AssetPhotos.Remove(photo);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(PhotoRejected, [photo.AssetId, photo.Id], ct, ("reason", why)).ConfigureAwait(false);
            return Result<Guid>.Success(photo.MediaId);
        }, cancellationToken).ConfigureAwait(false);
        if (!removed.IsSuccess)
        {
            return Result.Failure(removed.Error!);
        }

        await media.RemoveAsync(removed.Value, actor, cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    // ---- anyone's ---------------------------------------------------------------------------

    /// <summary>Verified assets, by name, of a kind or in a neighbourhood if asked; not audited, they're public.</summary>
    public Task<IReadOnlyList<PublicAsset>> PublicAsync(string? kind = null, Guid? neighbourhoodId = null, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<PublicAsset>>(async ct =>
        {
            IQueryable<AssetRecord> q = db.Assets.AsNoTracking().Where(a => a.Status == AssetStatuses.Verified);
            if (Optional(kind) is { } k)
            {
                q = q.Where(a => a.AssetKind == k);
            }

            if (neighbourhoodId is { } hood)
            {
                q = q.Where(a => a.NeighbourhoodId == hood);
            }

            List<AssetRecord> rows = await q.OrderBy(a => a.Name).ThenBy(a => a.Id).Take(2000).ToListAsync(ct).ConfigureAwait(false);
            List<Guid> ids = [.. rows.Select(a => a.Id)];
            var features = await db.AssetFeatures.AsNoTracking().Where(f => ids.Contains(f.AssetId)).Select(f => new { f.AssetId, f.TermId }).ToListAsync(ct).ConfigureAwait(false);
            var photos = await db.AssetPhotos.AsNoTracking().Where(p => ids.Contains(p.AssetId) && p.ReviewState == AssetPhotoStates.Approved)
                .OrderBy(p => p.CreatedAt).Select(p => new { p.AssetId, p.MediaId }).ToListAsync(ct).ConfigureAwait(false);
            return [.. rows.Select(a => new PublicAsset(a.Id, a.AssetKind, a.Name, a.AddressLine1, a.Locality, a.PostalCode, a.Location.Y, a.Location.X,
                a.NeighbourhoodId, a.Phone, a.WebsiteUrl,
                [.. features.Where(f => f.AssetId == a.Id).Select(f => f.TermId)],
                [.. photos.Where(p => p.AssetId == a.Id).Select(p => p.MediaId)]))];
        }, cancellationToken);

    // ---- helpers ----------------------------------------------------------------------------

    private AssetRecord New(string source, string? reference, UserId actor, DateTimeOffset now) => new()
    {
        Id = UuidV7.NewId(),
        TenantId = tenant.TenantId.Value,
        Status = AssetStatuses.Proposed,
        Confidence = AssetConfidence.Unverified,
        Source = source,
        SourceRef = reference,
        CreatedBy = actor.Value,
        CreatedAt = now,
        UpdatedAt = now,
    };

    private async Task ApplyAsync(AssetRecord a, AssetInput input, CancellationToken ct)
    {
        a.AssetKind = input.Kind!.Trim();
        a.Name = input.Name!.Trim();
        a.AddressLine1 = Optional(input.Address);
        a.Locality = Optional(input.Locality);
        a.PostalCode = Optional(input.PostalCode);
        a.Phone = Optional(input.Phone);
        a.WebsiteUrl = Optional(input.Website);
        a.Location = new Point(input.Longitude!.Value, input.Latitude!.Value) { SRID = 4326 };
        a.NeighbourhoodId = await geography.GetNeighbourhoodAtAsync(input.Longitude.Value, input.Latitude.Value, ct).ConfigureAwait(false);
    }

    private static Error? Check(AssetInput input)
    {
        if (!AssetKinds.All.Contains(Optional(input.Kind), StringComparer.Ordinal))
        {
            return Error.Validation("assets.kind", "Choose what kind of place it is.");
        }

        if (Optional(input.Name) is null or { Length: > MaxName })
        {
            return Error.Validation("assets.name", $"A name of up to {MaxName} characters.");
        }

        if (Optional(input.Address) is { Length: > MaxAddress } || Optional(input.Locality) is { Length: > MaxLocality }
            || Optional(input.PostalCode) is { Length: > MaxPostalCode } || Optional(input.Phone) is { Length: > MaxPhone })
        {
            return Error.Validation("assets.text", "The address, town, postal code or phone is too long.");
        }

        if (input.Latitude is not (>= -90 and <= 90) || input.Longitude is not (>= -180 and <= 180))
        {
            return Error.Validation("assets.location", "Give the latitude (-90 to 90) and longitude (-180 to 180) in decimal degrees.");
        }

        return Optional(input.Website) is { } site
               && (site.Length > MaxWebsite || !Uri.TryCreate(site, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            ? Error.Validation("assets.website", "A website starts with https:// or http://.")
            : null;
    }

    private Task<Result> MoveAsync(Guid assetId, string[] from, string action, Action<AssetRecord> change, CancellationToken cancellationToken) =>
        db.InTransactionAsync(async ct =>
        {
            AssetRecord? a = await db.Assets.FirstOrDefaultAsync(x => x.Id == assetId, ct).ConfigureAwait(false);
            if (a is null)
            {
                return Result.Failure(NoAsset());
            }

            if (!from.Contains(a.Status))
            {
                return Result.Failure(Error.Conflict("assets.state", "The asset isn't in a state that allows that."));
            }

            change(a);
            a.UpdatedAt = clock.StoredNow();
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await AuditAsync(action, [assetId], ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    private Task AuditAsync(string action, IReadOnlyCollection<Guid> subjects, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = action.StartsWith("landscape.asset_photo", StringComparison.Ordinal) ? "asset_photo" : "asset",
            SubjectIds = subjects,
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? n : null;

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a < b ? a : b;

    private static string? Optional(string? text) => text?.Trim() is { Length: > 0 } t ? t : null;

    private static Error NoAsset() => Error.NotFound("assets.not_found", "There's no such asset.");

    private static Error NoPhoto() => Error.NotFound("assets.no_photo", "There's no such photo.");
}

/// <summary>A CSV reader for imports: commas, double-quoted fields with doubled quotes, any line ending.</summary>
public static class AssetCsv
{
    public static IReadOnlyList<IReadOnlyList<string>> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<List<string>> rows = [];
        List<string> row = [];
        System.Text.StringBuilder cell = new();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    cell.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(cell.ToString());
                cell.Clear();
                if (row.Any(v => v.Length > 0))
                {
                    rows.Add(row);
                }

                row = [];
            }
            else
            {
                cell.Append(c);
            }
        }

        row.Add(cell.ToString());
        if (row.Any(v => v.Length > 0))
        {
            rows.Add(row);
        }

        // A byte-order mark on the header isn't part of its first name.
        if (rows.Count > 0 && rows[0].Count > 0)
        {
            rows[0][0] = rows[0][0].TrimStart('﻿');
        }

        return rows;
    }
}

public static class LandscapeServices
{
    /// <summary>The Landscape module's services (M7): the asset inventory (D137). Needs the Landscape context, Platform's queries and its media library.</summary>
    public static IServiceCollection AddLandscape(this IServiceCollection services)
    {
        services.AddScoped<AssetInventory>();
        services.AddScoped<Field.FieldWork>();
        services.AddScoped<Surveys.Surveying>();
        // Supply against need (D141) counts programs through Opportunities' ISupplyQueries, which the host registers.
        services.AddScoped<Supply.SupplyAndNeed>();
        services.AddScoped<Transit.TransitFeeds>();
        Infrastructure.Screening.ScreeningServices.AddLocalScreening(services);
        return services;
    }
}

using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Attendance;
using BrightTime.Ui.Shared.Platform;

namespace BrightTime.Ui.Shared.Field;

/// <summary>An assignment taken onto the phone (D139): its bundle as the server gave it, and when.</summary>
public sealed record FieldPack(FieldBundle Bundle, DateTimeOffset TakenAt)
{
    public Guid AssignmentId => Bundle.Assignment.Id;
}

/// <summary>
/// What the collector saw at one place, recorded on the phone and not yet taken by the server.
/// <c>HasPhoto</c>: a sealed photo waits beside it, to follow once it's sent. <c>Label</c> is what
/// to call it in lists: the new place's name, or the inventory's name for it.
/// </summary>
public sealed record FieldRecord(
    Guid ClientRecordId, Guid AssignmentId, string Kind, Guid? AssetId, string? AssetKind, string? Name, IReadOnlyList<Guid> Features,
    string? Note, double Latitude, double Longitude, decimal? AccuracyM, DateTimeOffset CapturedAt, bool HasPhoto, string Label);

/// <summary>A photo whose observation the server has taken, waiting to follow it.</summary>
public sealed record WaitingPhoto(Guid ClientRecordId, Guid ObservationId, Guid AssignmentId, string Label);

/// <summary>A record or photo the server refused, with its error code, to look at.</summary>
public sealed record FieldProblem(Guid AssignmentId, string Label, string Code, bool IsPhoto);

/// <summary>What the collector chose for one record, before the phone adds where and when.</summary>
public sealed record FieldDraft(Guid AssignmentId, string Kind, Guid? AssetId, string? AssetKind, string? Name, IReadOnlyList<Guid> Features, string? Note);

/// <summary>
/// What a send did. <see cref="SignedOut"/>: nothing went, because the records wait for their
/// collector's session. <see cref="Stopped"/> is a refusal of a whole batch, other than no signal.
/// </summary>
public sealed record FieldSyncSummary(int Sent, int Photos, int Problems, int Pending, int PhotosWaiting, bool Offline, bool SignedOut, ApiProblem? Stopped = null);

/// <summary>
/// Field collection on the phone (M7, D139): an assignment taken offline, places recorded with
/// the position and an optional photo, and everything sent in batches when there's a signal.
/// </summary>
/// <remarks>
/// <para>
/// Every document is sealed (<see cref="SealedStore"/>) and kept per collector: the packs, the
/// queue, the photos waiting, the problems, and each photo. Signing out keeps them, unreadable to
/// anyone else on the phone through the app; they go with the collector's next session, never
/// another person's. A young person is signed out whenever the app restarts, so they sign in
/// again to send.
/// </para>
/// <para>
/// The server takes observations under this phone's own field device id; each record carries a
/// fresh client id, so a batch whose answer was lost is sent again safely and answered
/// <c>duplicate</c>, with the first one's id. Photos follow their observation: one already there
/// (<c>field.photo_taken</c>) counts as sent.
/// </para>
/// <para>
/// A revoked attendance device wipes the sealed store (D52), and these records with it: the
/// phone is presumed lost, so what it held must not be readable.
/// </para>
/// </remarks>
public sealed class OfflineField(BrightTimeApi api, AppSession session, SealedStore store, ISecretStore secrets, TimeProvider time) : IDisposable
{
    public const string DeviceIdKey = "brighttime.field_device";

    /// <summary>The server's limit on one batch.</summary>
    public const int BatchSize = 100;

    /// <summary>The server's limits on what's typed.</summary>
    public const int MaxName = 200;

    public const int MaxNote = 1000;

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The signed-in collector, whose documents these are; null signed out.</summary>
    public Guid? Collector => session.Me?.Id;

    /// <summary>Takes an assignment onto the phone, replacing any earlier copy of it.</summary>
    public async Task<ApiResult<FieldPack>> TakeOfflineAsync(Guid assignment, CancellationToken cancellationToken = default)
    {
        if (Collector is not { } me)
        {
            return ApiResult<FieldPack>.Failure(SignedOutProblem);
        }

        ApiResult<FieldBundle> bundle = await api.FieldBundleAsync(assignment, cancellationToken).ConfigureAwait(false);
        if (bundle.Value is not { } found)
        {
            return ApiResult<FieldPack>.Failure(bundle.Problem!);
        }

        FieldPack pack = new(found, time.GetUtcNow());
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<FieldPack> packs = [.. (await PacksAsync().ConfigureAwait(false)).Where(p => p.AssignmentId != assignment)];
            packs.Add(pack);
            await store.SaveAsync(Name(me, "packs"), packs).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return ApiResult<FieldPack>.Success(pack);
    }

    public async Task<IReadOnlyList<FieldPack>> PacksAsync() =>
        Collector is { } me ? await store.LoadAsync<List<FieldPack>>(Name(me, "packs")).ConfigureAwait(false) ?? [] : [];

    public async Task<FieldPack?> PackAsync(Guid assignment) =>
        (await PacksAsync().ConfigureAwait(false)).FirstOrDefault(p => p.AssignmentId == assignment);

    public async Task<IReadOnlyList<FieldRecord>> QueueAsync() =>
        Collector is { } me ? await store.LoadAsync<List<FieldRecord>>(Name(me, "queue")).ConfigureAwait(false) ?? [] : [];

    public async Task<IReadOnlyList<WaitingPhoto>> WaitingPhotosAsync() =>
        Collector is { } me ? await store.LoadAsync<List<WaitingPhoto>>(Name(me, "photos")).ConfigureAwait(false) ?? [] : [];

    public async Task<IReadOnlyList<FieldProblem>> ProblemsAsync() =>
        Collector is { } me ? await store.LoadAsync<List<FieldProblem>>(Name(me, "problems")).ConfigureAwait(false) ?? [] : [];

    /// <summary>
    /// Records a place on the phone, with where the collector stood and when, and its photo sealed
    /// beside it. Null when signed out, or when the draft doesn't match the pack it's for.
    /// </summary>
    public async Task<FieldRecord?> RecordAsync(FieldDraft draft, GeoFix fix, byte[]? photo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (Collector is not { } me || await PackAsync(draft.AssignmentId).ConfigureAwait(false) is not { } pack || Label(draft, pack) is not { } label)
        {
            return null;
        }

        FieldRecord record = new(Guid.NewGuid(), draft.AssignmentId, draft.Kind, draft.Kind == NewAsset ? null : draft.AssetId,
            draft.Kind == NewAsset ? draft.AssetKind : null, Trimmed(draft.Name, MaxName), [.. draft.Features.Distinct()], Trimmed(draft.Note, MaxNote),
            fix.Latitude, fix.Longitude, fix.AccuracyMetres is { } m ? Math.Round((decimal)m, 1) : null, time.GetUtcNow(), photo is { Length: > 0 }, label);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (record.HasPhoto)
            {
                await store.SaveAsync(PhotoName(me, record.ClientRecordId), photo).ConfigureAwait(false);
            }

            List<FieldRecord> queue = [.. await QueueAsync().ConfigureAwait(false), record];
            await store.SaveAsync(Name(me, "queue"), queue).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return record;
    }

    /// <summary>Takes back a record not yet sent, and its photo.</summary>
    public async Task ForgetAsync(Guid clientRecordId, CancellationToken cancellationToken = default)
    {
        if (Collector is not { } me)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<FieldRecord> queue = [.. await QueueAsync().ConfigureAwait(false)];
            if (queue.RemoveAll(r => r.ClientRecordId == clientRecordId) > 0)
            {
                await store.SaveAsync(Name(me, "queue"), queue).ConfigureAwait(false);
                await store.DeleteAsync(PhotoName(me, clientRecordId)).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Sends what's waiting: the records, a hundred at a time, then the photos. A record the server
    /// took or already had leaves the queue; one it refused becomes a problem, and its photo goes.
    /// Nothing is lost without a signal; a refused batch stops the send and keeps everything.
    /// </summary>
    public async Task<FieldSyncSummary> SyncAsync(CancellationToken cancellationToken = default)
    {
        if (Collector is not { } me)
        {
            return new FieldSyncSummary(0, 0, 0, 0, 0, Offline: false, SignedOut: true);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendAsync(me, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Clears the problems once the collector has looked at them.</summary>
    public async Task DismissProblemsAsync()
    {
        if (Collector is { } me)
        {
            await store.SaveAsync(Name(me, "problems"), new List<FieldProblem>()).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lets go of packs the server no longer takes records for (sent in, accepted, or the campaign
    /// no longer active) once nothing for them waits on the phone.
    /// </summary>
    public async Task ForgetClosedAsync(IReadOnlyList<FieldAssignment> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (Collector is not { } me)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            IReadOnlyList<FieldPack> packs = await PacksAsync().ConfigureAwait(false);
            HashSet<Guid> waiting = [.. (await QueueAsync().ConfigureAwait(false)).Select(r => r.AssignmentId)];
            HashSet<Guid> open = [.. current.Where(a => a.IsOpen).Select(a => a.Id)];
            List<FieldPack> kept = [.. packs.Where(p => open.Contains(p.AssignmentId) || waiting.Contains(p.AssignmentId))];
            if (kept.Count != packs.Count)
            {
                await store.SaveAsync(Name(me, "packs"), kept).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>What a send says when nobody is signed in.</summary>
    public static ApiProblem SignedOutProblem { get; } = new(ApiProblem.Prefix + "http-401", null, 401);

    private const string NewAsset = "new_asset";

    private async Task<FieldSyncSummary> SendAsync(Guid me, CancellationToken cancellationToken)
    {
        List<FieldRecord> queue = [.. await QueueAsync().ConfigureAwait(false)];
        List<WaitingPhoto> photos = [.. await WaitingPhotosAsync().ConfigureAwait(false)];
        List<FieldProblem> problems = [.. await ProblemsAsync().ConfigureAwait(false)];
        string device = await DeviceIdAsync().ConfigureAwait(false);
        int sent = 0;
        int refused = 0;
        int photosSent = 0;
        bool offline = false;
        ApiProblem? stopped = null;

        foreach (FieldRecord[] chunk in queue.ToList().Chunk(BatchSize))
        {
            ApiResult<IReadOnlyList<FieldSyncOutcome>> answer = await api.SyncFieldAsync(device,
                [.. chunk.Select(r => new FieldObservationInput(r.ClientRecordId, r.AssignmentId, r.Kind, r.AssetId, r.AssetKind, r.Name, r.Features, r.Note,
                    r.Latitude, r.Longitude, r.AccuracyM, r.CapturedAt))], cancellationToken).ConfigureAwait(false);
            if (answer.Problem is { } problem)
            {
                offline = problem.Type == ApiProblem.OfflineType;
                stopped = offline ? null : problem;
                break;
            }

            Dictionary<Guid, FieldSyncOutcome> outcomes = answer.Value!.ToDictionary(o => o.ClientRecordId);
            foreach (FieldRecord record in chunk)
            {
                if (!outcomes.TryGetValue(record.ClientRecordId, out FieldSyncOutcome? outcome))
                {
                    continue;
                }

                queue.Remove(record);
                if (outcome is { Status: "created" or "duplicate", Id: { } observation })
                {
                    sent++;
                    if (record.HasPhoto)
                    {
                        photos.Add(new WaitingPhoto(record.ClientRecordId, observation, record.AssignmentId, record.Label));
                    }
                }
                else
                {
                    refused++;
                    problems.Add(new FieldProblem(record.AssignmentId, record.Label, outcome.Code ?? "field.refused", IsPhoto: false));
                    await store.DeleteAsync(PhotoName(me, record.ClientRecordId)).ConfigureAwait(false);
                }
            }

            // Saved after each batch: a send cut short loses no answer it had.
            await SaveAsync(me, queue, photos, problems).ConfigureAwait(false);
        }

        if (!offline && stopped is null)
        {
            foreach (WaitingPhoto photo in photos.ToList())
            {
                byte[]? jpeg = await store.LoadAsync<byte[]>(PhotoName(me, photo.ClientRecordId)).ConfigureAwait(false);
                ApiResult uploaded = jpeg is { Length: > 0 } ? await api.FieldPhotoAsync(photo.ObservationId, jpeg, cancellationToken).ConfigureAwait(false) : ApiResult.Success;
                if (uploaded.Problem is { Type: ApiProblem.OfflineType })
                {
                    offline = true;
                    break;
                }

                if (uploaded.Problem is { } problem && problem.Code != "field.photo_taken")
                {
                    refused++;
                    problems.Add(new FieldProblem(photo.AssignmentId, photo.Label, problem.Code ?? "field.photo", IsPhoto: true));
                }
                else if (jpeg is { Length: > 0 })
                {
                    photosSent++;
                }

                photos.Remove(photo);
                await store.DeleteAsync(PhotoName(me, photo.ClientRecordId)).ConfigureAwait(false);
                await store.SaveAsync(Name(me, "photos"), photos).ConfigureAwait(false);
            }
        }

        await SaveAsync(me, queue, photos, problems).ConfigureAwait(false);
        return new FieldSyncSummary(sent, photosSent, refused, queue.Count, photos.Count, offline, SignedOut: false, stopped);
    }

    private async Task SaveAsync(Guid me, List<FieldRecord> queue, List<WaitingPhoto> photos, List<FieldProblem> problems)
    {
        await store.SaveAsync(Name(me, "queue"), queue).ConfigureAwait(false);
        await store.SaveAsync(Name(me, "photos"), photos).ConfigureAwait(false);
        await store.SaveAsync(Name(me, "problems"), problems).ConfigureAwait(false);
    }

    /// <summary>What a draft is called in lists, or null when it doesn't fit its pack.</summary>
    private static string? Label(FieldDraft draft, FieldPack pack)
    {
        if (draft.Kind == NewAsset)
        {
            return Trimmed(draft.Name, MaxName) is { } name && draft.AssetKind is { } kind && pack.Bundle.Kinds.Contains(kind) ? name : null;
        }

        return draft.Kind is "confirm_asset" or "asset_closed" && pack.Bundle.Assets.FirstOrDefault(a => a.Id == draft.AssetId) is { } asset ? asset.Name : null;
    }

    private static string? Trimmed(string? text, int max) =>
        text?.Trim() is { Length: > 0 } t ? (t.Length > max ? t[..max] : t) : null;

    private static string Name(Guid me, string document) => $"field.{me:N}.{document}";

    private static string PhotoName(Guid me, Guid record) => $"field.{me:N}.photo.{record:N}";

    private async Task<string> DeviceIdAsync()
    {
        if (await secrets.GetAsync(DeviceIdKey).ConfigureAwait(false) is { Length: > 0 } known)
        {
            return known;
        }

        string id = "app-" + Guid.NewGuid().ToString("N");
        await secrets.SetAsync(DeviceIdKey, id).ConfigureAwait(false);
        return id;
    }
}

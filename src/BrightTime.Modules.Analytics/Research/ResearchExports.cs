using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Analytics.Persistence;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Analytics.Research;

/// <summary>What a researcher asks for: why, over which days, and how many people each group must hold.</summary>
public sealed record ResearchRequest(string? Purpose, DateOnly? From, DateOnly? To, int? K);

/// <summary>
/// A research export as its requester or the county's organisers see it (D146). <see cref="RequestedBy"/>
/// is the requester's email for organisers, and null for the requester themselves.
/// </summary>
public sealed record ResearchExportView(
    Guid Id, string State, string Purpose, DateOnly From, DateOnly To, int K, DateTimeOffset CreatedAt, bool Mine, string? RequestedBy,
    string? DuaReference, string? DecisionNote, DateTimeOffset? DecidedAt, int? Rows, int? Dropped, int? Level, DateTimeOffset? ExpiresAt);

/// <summary>A finished extract, to hand to its requester.</summary>
public sealed record ResearchFile(byte[] Bytes, string FileName);

/// <summary>An export as stored.</summary>
public sealed record ResearchExportRecord(
    Guid Id, Guid RequestedBy, string Purpose, string Spec, int K, string State, string? DuaReference, string? DecisionNote,
    DateTimeOffset CreatedAt, DateTimeOffset? DecidedAt, int? RowCount, int? Dropped, string Generalisation, DateTimeOffset? ExpiresAt, byte[]? Artifact);

/// <summary>
/// Research exports (D146, plan/09): a researcher or an organiser asks for a de-identified extract
/// with a purpose of a sentence at least, a period and k; another of the county's organisers approves
/// it with a data-use agreement reference, or refuses it with a reason; approval makes it, k-anonymous
/// (<see cref="ResearchExtract"/>), and it's the requester's to download for <see cref="AvailableDays"/>
/// days, unless revoked. Every step is audited, each download too.
/// </summary>
public sealed class ResearchExports(
    AnalyticsDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock, IGeographyQueries geography, ITaxonomyQueries taxonomy, IIdentityQueries identity)
{
    public const string Requested = "analytics.research_export.requested";
    public const string Approved = "analytics.research_export.approved";
    public const string Rejected = "analytics.research_export.rejected";
    public const string Revoked = "analytics.research_export.revoked";
    public const string Downloaded = "analytics.research_export.downloaded";
    public const string Expired = "analytics.research_export.expired";

    public const int AvailableDays = 30;
    public const int MaxPeriodDays = 730;
    public const int MinK = 5;
    public const int MaxK = 50;
    public const int MaxPurpose = 2000;
    public const int MinPurpose = 40;
    public const int MaxNote = 1000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<Result<Guid>> RequestAsync(ResearchRequest input, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        string purpose = input.Purpose?.Trim() ?? "";
        if (purpose.Length is < MinPurpose or > MaxPurpose)
        {
            return Result<Guid>.Failure(Error.Validation("research.purpose", $"Say what the data is for in a sentence or more: {MinPurpose} to {MaxPurpose} characters."));
        }

        DateOnly today = Today();
        if (input.From is not { } from || input.To is not { } to || from >= to || to > today.AddDays(1) || to.DayNumber - from.DayNumber > MaxPeriodDays)
        {
            return Result<Guid>.Failure(Error.Validation("research.period", $"A period of up to {MaxPeriodDays} days, ending by today."));
        }

        int k = input.K ?? 10;
        if (k is < MinK or > MaxK)
        {
            return Result<Guid>.Failure(Error.Validation("research.k", $"Every group must hold {MinK} to {MaxK} people."));
        }

        Guid id = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        Guid by = actor.Value;
        string spec = JsonSerializer.Serialize(new { from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
        short kk = (short)k;
        DateTimeOffset now = clock.StoredNow();
        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into analytics.research_export (id, tenant_id, requested_by, purpose, spec, k_anonymity, state, created_at)
                 values ({id}, {tenantId}, {by}, {purpose}, {spec}::jsonb, {kk}, 'requested', {now})
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Requested, id, ct, ("k", k.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return Result<Guid>.Success(id);
    }

    /// <summary>The requester's own exports, newest first.</summary>
    public async Task<IReadOnlyList<ResearchExportView>> MineAsync(UserId actor, CancellationToken cancellationToken = default)
    {
        Guid me = actor.Value;
        List<ResearchExportRecord> found = await db.InTransactionAsync(ct => Query(db.Database.SqlQueryRaw<ResearchExportRecord>(
            Select + " where requested_by = {0} order by created_at desc", me), ct), cancellationToken).ConfigureAwait(false);
        return [.. found.Select(r => View(r, actor, null))];
    }

    /// <summary>Every export, waiting ones first, for the county's organisers.</summary>
    public async Task<IReadOnlyList<ResearchExportView>> AllAsync(UserId actor, CancellationToken cancellationToken = default)
    {
        List<ResearchExportRecord> found = await db.InTransactionAsync(ct => Query(db.Database.SqlQueryRaw<ResearchExportRecord>(
            Select + " order by (state = 'requested') desc, created_at desc"), ct), cancellationToken).ConfigureAwait(false);
        IReadOnlyDictionary<Guid, string> emails = found.Count == 0
            ? new Dictionary<Guid, string>()
            : await identity.GetAdultEmailsAsync([.. found.Select(r => r.RequestedBy).Distinct()], cancellationToken).ConfigureAwait(false);
        return [.. found.Select(r => View(r, actor, emails.GetValueOrDefault(r.RequestedBy, "")))];
    }

    /// <summary>
    /// Approves a request with its data-use agreement reference, and makes the extract. Not the
    /// requester's own: someone else has to agree the data may go.
    /// </summary>
    public async Task<Result> ApproveAsync(Guid exportId, string? duaReference, UserId actor, CancellationToken cancellationToken = default)
    {
        string dua = duaReference?.Trim() ?? "";
        if (dua.Length is 0 or > 200)
        {
            return Result.Failure(Error.Validation("research.dua", "Give the data-use agreement's reference, up to 200 characters."));
        }

        ResearchExportRecord? found = await FindAsync(exportId, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return Result.Failure(NoExport());
        }

        if (found.RequestedBy == actor.Value)
        {
            return Result.Failure(Error.Forbidden("research.own", "Someone else has to approve an export you asked for."));
        }

        if (found.State != "requested")
        {
            return Result.Failure(Error.Conflict("research.state", "That export has already been decided."));
        }

        Spec spec = JsonSerializer.Deserialize<Spec>(found.Spec, Json)!;
        DateOnly from = DateOnly.ParseExact(spec.From, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateOnly to = DateOnly.ParseExact(spec.To, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        List<ResearchSource> source = await SourceAsync(from, to, cancellationToken).ConfigureAwait(false);

        // A key for this export alone, gone when this method returns.
        byte[] key = RandomNumberGenerator.GetBytes(32);
        ResearchExtractResult extract = ResearchExtract.Build(source, found.K, key);
        CryptographicOperations.ZeroMemory(key);
        DateTimeOffset now = clock.StoredNow();
        DateTimeOffset expires = now.AddDays(AvailableDays);
        byte[] artifact = Zip(extract, found, dua, from, to, expires);
        string generalisation = JsonSerializer.Serialize(new { level = extract.Level, dropped = extract.Dropped, people = extract.People, smallestGroup = extract.SmallestGroup }, Json);
        Guid by = actor.Value;
        int rows = extract.Rows.Count;
        int dropped = extract.Dropped;
        bool updated = await db.InTransactionAsync(async ct =>
        {
            int changed = await db.Database.ExecuteSqlAsync(
                $"""
                 update analytics.research_export
                    set state = 'available', approved_by = {by}, approved_at = {now}, decided_by = {by}, decided_at = {now}, dua_reference = {dua},
                        artifact = {artifact}, generated_at = {now}, expires_at = {expires}, row_count = {rows}, suppressed_cell_count = {dropped},
                        generalisation = {generalisation}::jsonb
                  where id = {exportId} and state = 'requested'
                 """, ct).ConfigureAwait(false);
            if (changed == 1)
            {
                await AuditAsync(Approved, exportId, ct, ("rows", rows.ToString(CultureInfo.InvariantCulture)), ("dropped", dropped.ToString(CultureInfo.InvariantCulture)),
                    ("level", extract.Level.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            }

            return changed == 1;
        }, cancellationToken).ConfigureAwait(false);
        return updated ? Result.Success() : Result.Failure(Error.Conflict("research.state", "That export has already been decided."));
    }

    /// <summary>Refuses a request, with the reason the requester will read.</summary>
    public Task<Result> RejectAsync(Guid exportId, string? note, UserId actor, CancellationToken cancellationToken = default)
    {
        string reason = note?.Trim() ?? "";
        if (reason.Length is 0 or > MaxNote)
        {
            return Task.FromResult(Result.Failure(Error.Validation("research.note", $"Say why, in up to {MaxNote} characters.")));
        }

        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            int changed = await db.Database.ExecuteSqlAsync(
                $"update analytics.research_export set state = 'rejected', decided_by = {by}, decided_at = {now}, decision_note = {reason} where id = {exportId} and state = 'requested'", ct)
                .ConfigureAwait(false);
            if (changed == 0)
            {
                return await ExistsAsync(exportId, ct).ConfigureAwait(false) ? Result.Failure(Error.Conflict("research.state", "That export has already been decided.")) : Result.Failure(NoExport());
            }

            await AuditAsync(Rejected, exportId, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>Withdraws an available extract before it expires: its file is deleted.</summary>
    public Task<Result> RevokeAsync(Guid exportId, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            int changed = await db.Database.ExecuteSqlAsync(
                $"update analytics.research_export set state = 'revoked', revoked_at = {now}, artifact = null where id = {exportId} and state = 'available'", ct).ConfigureAwait(false);
            if (changed == 0)
            {
                return await ExistsAsync(exportId, ct).ConfigureAwait(false) ? Result.Failure(Error.Conflict("research.state", "Only an available export can be revoked.")) : Result.Failure(NoExport());
            }

            await AuditAsync(Revoked, exportId, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>The extract, for its requester only, while it's available; each download is audited.</summary>
    public async Task<Result<ResearchFile>> DownloadAsync(Guid exportId, UserId actor, CancellationToken cancellationToken = default)
    {
        ResearchExportRecord? found = await FindAsync(exportId, cancellationToken).ConfigureAwait(false);
        if (found is null || found.RequestedBy != actor.Value)
        {
            return Result<ResearchFile>.Failure(NoExport());
        }

        if (found.State != "available" || found.Artifact is null || found.ExpiresAt <= clock.UtcNow)
        {
            return Result<ResearchFile>.Failure(Error.Conflict("research.unavailable", "That export isn't available."));
        }

        await db.InTransactionAsync(async ct =>
        {
            await AuditAsync(Downloaded, exportId, ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return Result<ResearchFile>.Success(new ResearchFile(found.Artifact, $"research-export-{found.CreatedAt:yyyyMMdd}-{exportId.ToString("N")[..8]}.zip"));
    }

    /// <summary>Marks the extracts past their time expired and deletes their files; returns how many.</summary>
    public Task<int> ExpireAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            List<Guid> due = await db.Database.SqlQuery<Guid>(
                $"select id as \"Value\" from analytics.research_export where state = 'available' and expires_at <= {now}").ToListAsync(ct).ConfigureAwait(false);
            foreach (Guid id in due)
            {
                await db.Database.ExecuteSqlAsync($"update analytics.research_export set state = 'expired', artifact = null where id = {id}", ct).ConfigureAwait(false);
                await AuditAsync(Expired, id, ct).ConfigureAwait(false);
            }

            return due.Count;
        }, cancellationToken);
    }

    // ---- making the extract --------------------------------------------------------------------

    private async Task<List<ResearchSource>> SourceAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        List<StoredDay> days = await db.InTransactionAsync(ct => db.Database.SqlQuery<StoredDay>(
                $"""
                 select youth_key as "YouthKey", activity_date as "Day", listing_id as "ListingId", neighbourhood_id as "NeighbourhoodId",
                        category_term_id as "CategoryId", age_band as "AgeBand", present_count as "Present", attendance_minutes as "Minutes"
                   from analytics.participation_youth_day
                  where activity_date >= {from} and activity_date < {to}
                 """).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        Dictionary<Guid, NeighbourhoodEntry> hoods = (await geography.GetNeighbourhoodListAsync("en", cancellationToken).ConfigureAwait(false)).ToDictionary(h => h.Id);
        Guid[] categoryIds = [.. days.Where(d => d.CategoryId is not null).Select(d => d.CategoryId!.Value).Distinct()];
        Dictionary<Guid, string> categories = categoryIds.Length == 0 ? [] : (await taxonomy.GetTermsAsync(categoryIds, "en", cancellationToken).ConfigureAwait(false))
            .ToDictionary(t => t.Id, t => t.Code);
        return [.. days.Select(d =>
        {
            NeighbourhoodEntry? hood = d.NeighbourhoodId is { } h ? hoods.GetValueOrDefault(h) : null;
            return new ResearchSource(d.YouthKey, d.Day, d.ListingId, hood?.Code, hood?.ParentCode,
                d.CategoryId is { } c ? categories.GetValueOrDefault(c) : null, d.AgeBand, d.Present, d.Minutes);
        })];
    }

    private static byte[] Zip(ResearchExtractResult extract, ResearchExportRecord request, string dua, DateOnly from, DateOnly to, DateTimeOffset expires)
    {
        string[] levels = ["as recorded", "neighbourhood generalised to town", "area generalised to the county", "and school-age bands to 5_17", "and category to any"];
        string readme = string.Join('\n',
            "BrightTime research export",
            "",
            $"Purpose: {request.Purpose}",
            $"Data-use agreement: {dua}",
            $"Period: {from:yyyy-MM-dd} to {to:yyyy-MM-dd} (the end not included)",
            $"k-anonymity: every combination of age_band, area and category holds at least {request.K} people.",
            $"Generalisation level {extract.Level}: {string.Join(", ", levels.Take(extract.Level + 1))}.",
            $"Rows: {extract.Rows.Count}; people: {extract.People}; rows dropped for being in smaller groups: {extract.Dropped}.",
            $"Available until {expires:yyyy-MM-dd}.",
            "",
            "One row per young person, area and category: days_attended (days they were there), minutes, programs.",
            "person is a pseudonym made for this export alone, with a key that was thrown away: it can't be",
            "joined to another export or turned back into anyone. Age band is the one on their latest day.",
            "area is a neighbourhood or town code, or 'county'; category is a category code, or 'any'.",
            "");
        using MemoryStream buffer = new();
        using (ZipArchive zip = new(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "research.csv", ResearchExtract.Csv(extract.Rows));
            Write(zip, "README.txt", readme);
        }

        return buffer.ToArray();

        static void Write(ZipArchive zip, string name, string text)
        {
            using Stream entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            byte[] bytes = new UTF8Encoding(false).GetBytes(text);
            entry.Write(bytes);
        }
    }

    // ---- helpers -------------------------------------------------------------------------------

    /// <summary>The columns read; the rest of each query is a constant, with its values as parameters.</summary>
    private const string Select =
        """
        select id as "Id", requested_by as "RequestedBy", purpose as "Purpose", spec::text as "Spec", k_anonymity::int as "K", state as "State",
               dua_reference as "DuaReference", decision_note as "DecisionNote", created_at as "CreatedAt", decided_at as "DecidedAt",
               row_count as "RowCount", suppressed_cell_count as "Dropped", generalisation::text as "Generalisation", expires_at as "ExpiresAt", artifact as "Artifact"
          from analytics.research_export
        """;

    private static Task<List<ResearchExportRecord>> Query(IQueryable<ResearchExportRecord> query, CancellationToken ct) => query.ToListAsync(ct);

    private Task<ResearchExportRecord?> FindAsync(Guid exportId, CancellationToken cancellationToken) =>
        db.InTransactionAsync(ct => db.Database.SqlQueryRaw<ResearchExportRecord>(Select + " where id = {0}", exportId).FirstOrDefaultAsync(ct), cancellationToken);

    private async Task<bool> ExistsAsync(Guid exportId, CancellationToken ct) =>
        await db.Database.SqlQuery<bool>($"select exists (select 1 from analytics.research_export where id = {exportId}) as \"Value\"").SingleAsync(ct).ConfigureAwait(false);

    private ResearchExportView View(ResearchExportRecord r, UserId actor, string? requestedBy)
    {
        Spec spec = JsonSerializer.Deserialize<Spec>(r.Spec, Json)!;
        int? level = r.Generalisation is { Length: > 2 } g && JsonDocument.Parse(g).RootElement.TryGetProperty("level", out JsonElement l) ? l.GetInt32() : null;
        string state = r.State == "available" && r.ExpiresAt <= clock.UtcNow ? "expired" : r.State;
        return new ResearchExportView(r.Id, state, r.Purpose,
            DateOnly.ParseExact(spec.From, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateOnly.ParseExact(spec.To, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            r.K, r.CreatedAt, r.RequestedBy == actor.Value, requestedBy, r.DuaReference, r.DecisionNote, r.DecidedAt, r.RowCount, r.Dropped, level, r.ExpiresAt);
    }

    private DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, tenant.TimeZone).DateTime);

    private Task AuditAsync(string action, Guid subject, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "research_export",
            SubjectIds = [subject],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    private static Error NoExport() => Error.NotFound("research.no_export", "There's no such export.");

    private sealed record Spec(string From, string To);

    private sealed record StoredDay(byte[] YouthKey, DateOnly Day, Guid ListingId, Guid? NeighbourhoodId, Guid? CategoryId, string AgeBand, int Present, int Minutes);
}

using System.Security.Cryptography;
using System.Text;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Platform.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Text;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Platform.Clients;

/// <summary>
/// What a public API client may read (D149, <c>ck_api_client_scopes</c>). None reaches a young
/// person's data, by the schema's own check.
/// </summary>
public static class ApiScopes
{
    public const string Listings = "listings.read";
    public const string Organisations = "orgs.read";
    public const string Taxonomy = "taxonomy.read";
    public const string Geography = "geography.read";
    public const string Collections = "collections.read";
    public const string Calendar = "ical.read";

    public static readonly string[] All = [Listings, Organisations, Taxonomy, Geography, Collections, Calendar];
}

/// <summary>What an organiser writes about a client. <paramref name="ExpiresOn"/>: the last day, in the county's time, its key works (D205); none, and it doesn't run out.</summary>
public sealed record ApiClientInput(
    string? Name, string? ContactEmail, IReadOnlyList<string>? Scopes, int? RatePerMinute, IReadOnlyList<string>? AllowedOrigins, DateOnly? ExpiresOn = null);

/// <summary>A client as its organisers see it: never its key, only when it last changed.</summary>
public sealed record ApiClientView(
    Guid Id, string Name, string ClientId, IReadOnlyList<string> Scopes, int RatePerMinute, IReadOnlyList<string> AllowedOrigins, string? ContactEmail,
    bool IsEnabled, DateTimeOffset CreatedAt, DateTimeOffset? KeyRotatedAt, DateTimeOffset? RevokedAt, DateOnly? ExpiresOn = null);

/// <summary>A client and its key, shown once: when it's made, and when its key is rotated.</summary>
public sealed record ApiClientIssued(ApiClientView Client, string Key);

/// <summary>A key that checked out: whose it is, what it may read, how fast, and its last day (D205).</summary>
public sealed record ApiClientIdentity(
    Guid Id, Guid TenantId, string ClientId, IReadOnlyList<string> Scopes, int RatePerMinute, IReadOnlyList<string> AllowedOrigins, DateOnly? ExpiresOn = null);

/// <summary>An <c>api_client</c> row as read.</summary>
public sealed record ApiClientRecord(
    Guid Id, Guid TenantId, string Name, string ClientId, byte[]? SecretHash, string[] Scopes, int RatePerMinute, string[] AllowedOrigins,
    string? ContactEmail, bool IsEnabled, DateTimeOffset CreatedAt, DateTimeOffset? KeyRotatedAt, DateTimeOffset? RevokedAt, DateOnly? ExpiresOn);

/// <summary>
/// Public API clients (D149): a partner's key for <c>/api/v1/public</c>, made by the county's
/// organisers (<c>api_clients.manage</c>). The key is <c>{client id}.{secret}</c>, shown once; only
/// the secret's SHA-256 is kept. Rotating issues a new key and the old one stops; disabling stops it
/// until enabled again; revoking stops it for good. A key may run out (D205): it works through its
/// last day in the county's time, and is refused from the next; a new date, or none, starts it
/// again. Every change is audited.
/// </summary>
public sealed class ApiClients(PlatformDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock) : IApiClientDirectory, IApiKeyLetters
{
    public const string Created = "platform.api_client.created";
    public const string Changed = "platform.api_client.changed";
    public const string Rotated = "platform.api_client.rotated";
    public const string Revoked = "platform.api_client.revoked";

    public const int MaxOrigins = 20;

    /// <summary>How far ahead a key's last day may be (D205): three years.</summary>
    public const int MaxDaysAhead = 3 * 365;

    private const string Columns =
        """
        select id as "Id", tenant_id as "TenantId", name as "Name", client_id::text as "ClientId", secret_hash as "SecretHash", scopes as "Scopes",
               rate_limit_per_min as "RatePerMinute", allowed_origins as "AllowedOrigins", contact_email as "ContactEmail", is_enabled as "IsEnabled",
               created_at as "CreatedAt", key_rotated_at as "KeyRotatedAt", revoked_at as "RevokedAt", expires_on as "ExpiresOn"
          from platform.api_client
        """;

    public Task<IReadOnlyList<ApiClientView>> ListAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<ApiClientView>>(async ct =>
            [.. (await db.Database.SqlQueryRaw<ApiClientRecord>(Columns + " order by revoked_at is not null, name").ToListAsync(ct).ConfigureAwait(false)).Select(View)],
            cancellationToken);

    public async Task<Result<ApiClientIssued>> CreateAsync(ApiClientInput input, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (Check(input, null) is { } invalid)
        {
            return Result<ApiClientIssued>.Failure(invalid);
        }

        Guid id = UuidV7.NewId();
        string clientId = "bt" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        string secret = NewSecret();
        Guid tenantId = tenant.TenantId.Value;
        string name = input.Name!.Trim();
        string? email = input.ContactEmail?.Trim() is { Length: > 0 } e ? e : null;
        string[] scopes = [.. input.Scopes!.Distinct(StringComparer.Ordinal)];
        string[] origins = Origins(input.AllowedOrigins);
        int rate = input.RatePerMinute!.Value;
        DateOnly? expires = input.ExpiresOn;
        byte[] hash = Hash(secret);
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into platform.api_client (id, tenant_id, name, client_id, secret_hash, scopes, rate_limit_per_min, allowed_origins, contact_email,
                                                  is_enabled, created_at, created_by, key_rotated_at, updated_at, expires_on)
                 values ({id}, {tenantId}, {name}, {clientId}, {hash}, {scopes}, {rate}, {origins}, {email}, true, {now}, {by}, {now}, {now}, {expires})
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Created, id, ct, ExpiryDetail(expires)).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        ApiClientView view = (await FindAsync(id, cancellationToken).ConfigureAwait(false))!;
        return Result<ApiClientIssued>.Success(new ApiClientIssued(view, clientId + "." + secret));
    }

    /// <summary>Changes what a client may read, how fast, from where, who to contact, and when its key runs out. Its key stays.</summary>
    public async Task<Result> SaveAsync(Guid id, ApiClientInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        DateOnly? stored = (await FindAsync(id, cancellationToken).ConfigureAwait(false))?.ExpiresOn;
        if (Check(input, stored) is { } invalid)
        {
            return Result.Failure(invalid);
        }

        string name = input.Name!.Trim();
        string? email = input.ContactEmail?.Trim() is { Length: > 0 } e ? e : null;
        string[] scopes = [.. input.Scopes!.Distinct(StringComparer.Ordinal)];
        string[] origins = Origins(input.AllowedOrigins);
        int rate = input.RatePerMinute!.Value;
        DateOnly? expires = input.ExpiresOn;
        DateTimeOffset now = clock.StoredNow();
        return await ChangeAsync(id, Changed,
            ct => db.Database.ExecuteSqlAsync(
                $"""
                 update platform.api_client set name = {name}, contact_email = {email}, scopes = {scopes}, rate_limit_per_min = {rate},
                        allowed_origins = {origins}, expires_on = {expires}, updated_at = {now}
                  where id = {id} and revoked_at is null
                 """, ct), cancellationToken, ExpiryDetail(expires)).ConfigureAwait(false);
    }

    /// <summary>A new key; the old one stops at once.</summary>
    public async Task<Result<ApiClientIssued>> RotateAsync(Guid id, CancellationToken cancellationToken = default)
    {
        string secret = NewSecret();
        byte[] hash = Hash(secret);
        DateTimeOffset now = clock.StoredNow();
        Result changed = await ChangeAsync(id, Rotated,
            ct => db.Database.ExecuteSqlAsync(
                $"update platform.api_client set secret_hash = {hash}, key_rotated_at = {now}, updated_at = {now} where id = {id} and revoked_at is null", ct),
            cancellationToken).ConfigureAwait(false);
        if (!changed.IsSuccess)
        {
            return Result<ApiClientIssued>.Failure(changed.Error!);
        }

        ApiClientView view = (await FindAsync(id, cancellationToken).ConfigureAwait(false))!;
        return Result<ApiClientIssued>.Success(new ApiClientIssued(view, view.ClientId + "." + secret));
    }

    /// <summary>Stops or restarts a client's key, which stays the same.</summary>
    public Task<Result> SetEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return ChangeAsync(id, Changed,
            ct => db.Database.ExecuteSqlAsync($"update platform.api_client set is_enabled = {enabled}, updated_at = {now} where id = {id} and revoked_at is null", ct),
            cancellationToken, ("enabled", enabled ? "true" : "false"));
    }

    /// <summary>Stops a client for good: its key is forgotten, and it can't be enabled or rotated again.</summary>
    public Task<Result> RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return ChangeAsync(id, Revoked,
            ct => db.Database.ExecuteSqlAsync(
                $"update platform.api_client set revoked_at = {now}, is_enabled = false, secret_hash = null, updated_at = {now} where id = {id} and revoked_at is null", ct),
            cancellationToken);
    }

    /// <summary>
    /// Checks a key against the request's tenant: the client exists here, is enabled and not
    /// revoked, and the secret's hash matches. Null for anything else. Whether it has run out is
    /// <see cref="HasRunOut"/>'s question, asked after, so that only the key's holder learns it.
    /// </summary>
    public async Task<ApiClientIdentity?> VerifyAsync(string? key, CancellationToken cancellationToken = default) =>
        TrySplit(key, out string clientId, out string secret) ? Verify(await LookupAsync(clientId, cancellationToken).ConfigureAwait(false), secret) : null;

    /// <summary>The client a key names, in the request's tenant (RLS): a key from another county finds nothing.</summary>
    public Task<ApiClientRecord?> LookupAsync(string clientId, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(ct => db.Database.SqlQueryRaw<ApiClientRecord>(Columns + " where client_id = {0}", clientId).FirstOrDefaultAsync(ct), cancellationToken);

    /// <summary>A key is <c>{client id}.{secret}</c>; the client id is <c>bt</c> and 16 hex digits.</summary>
    public static bool TrySplit(string? key, out string clientId, out string secret)
    {
        clientId = secret = string.Empty;
        if (key is null || key.Length > 200 || key.IndexOf('.', StringComparison.Ordinal) is not (> 0 and var dot) || dot == key.Length - 1)
        {
            return false;
        }

        clientId = key[..dot];
        secret = key[(dot + 1)..];
        return true;
    }

    /// <summary>The client, if it's enabled, not revoked, and the secret's hash matches, compared in constant time.</summary>
    public static ApiClientIdentity? Verify(ApiClientRecord? found, string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return found is { IsEnabled: true, RevokedAt: null, SecretHash: { } stored } ok && CryptographicOperations.FixedTimeEquals(stored, Hash(secret))
            ? new ApiClientIdentity(ok.Id, ok.TenantId, ok.ClientId, ok.Scopes, ok.RatePerMinute, ok.AllowedOrigins, ok.ExpiresOn)
            : null;
    }

    /// <summary>Whether a client's key ran out before <paramref name="today"/>, the county's date: it works through its last day.</summary>
    public static bool HasRunOut(DateOnly? expiresOn, DateOnly today) => expiresOn is { } last && last < today;

    /// <summary>Today in the county's time, which is when keys run out.</summary>
    public DateOnly Today => clock.TodayIn(tenant.TimeZone);

    public async Task<IReadOnlyList<ApiClientSummary>> ListClientsAsync(CancellationToken cancellationToken = default) =>
        [.. (await ListAsync(cancellationToken).ConfigureAwait(false)).Select(Summary)];

    public async Task<ApiClientSummary?> FindClientAsync(Guid id, CancellationToken cancellationToken = default) =>
        await FindAsync(id, cancellationToken).ConfigureAwait(false) is { } found ? Summary(found) : null;

    private ApiClientSummary Summary(ApiClientView c) =>
        new(c.Id, c.Name, c.ClientId, c.IsEnabled && c.RevokedAt is null && !HasRunOut(c.ExpiresOn, Today), c.ExpiresOn, c.IsEnabled && c.RevokedAt is null,
            c.ContactEmail is not null);

    /// <summary>
    /// The moment a key with <paramref name="lastDay"/> stops (D206): the start of the next day in
    /// the county's zone, or the first moment after it if a clock change skips it.
    /// </summary>
    public static DateTimeOffset StopsAt(DateOnly lastDay, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        DateTime next = lastDay.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(next))
        {
            next = next.AddMinutes(30);
        }

        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUniversalTime();
    }

    public async Task<ApiKeyLetter?> LetterAsync(Guid clientId, DateOnly lastDay, string notice, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notice);
        DateOnly today = Today;
        bool fits = notice switch
        {
            ApiKeyExpiryMail.Expiring => lastDay >= today,
            ApiKeyExpiryMail.Lapsed => lastDay < today,
            _ => false,
        };
        if (!fits)
        {
            return null;
        }

        bool lapsed = notice == ApiKeyExpiryMail.Lapsed;
        return await db.InTransactionAsync(ct => db.Database.SqlQuery<ApiKeyLetter>(
                $"""
                 select c.contact_email as "To", c.name as "Name", c.client_id::text as "ClientId", c.expires_on as "LastDay", t.region_name as "Region"
                   from platform.api_client c join platform.tenant t on t.id = c.tenant_id
                  where c.id = {clientId} and c.is_enabled and c.revoked_at is null and c.contact_email is not null and c.expires_on = {lastDay}
                    and (case when {lapsed} then c.contact_lapsed_for else c.contact_warned_for end) is distinct from {lastDay}
                 """)
            .FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
    }

    public Task MarkToldAsync(Guid clientId, DateOnly lastDay, string notice, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(ct => notice == ApiKeyExpiryMail.Lapsed
                ? db.Database.ExecuteSqlAsync($"update platform.api_client set contact_lapsed_for = {lastDay} where id = {clientId}", ct)
                : db.Database.ExecuteSqlAsync($"update platform.api_client set contact_warned_for = {lastDay} where id = {clientId}", ct),
            cancellationToken);

    public async Task<ApiClientView?> FindAsync(Guid id, CancellationToken cancellationToken = default)
    {
        ApiClientRecord? found = await db.InTransactionAsync(ct =>
            db.Database.SqlQueryRaw<ApiClientRecord>(Columns + " where id = {0}", id).FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        return found is null ? null : View(found);
    }

    private Task<Result> ChangeAsync(Guid id, string action, Func<CancellationToken, Task<int>> change, CancellationToken cancellationToken, params (string Key, string Value)[] detail) =>
        db.InTransactionAsync(async ct =>
        {
            if (await change(ct).ConfigureAwait(false) == 0)
            {
                bool exists = await db.Database.SqlQuery<bool>($"select exists (select 1 from platform.api_client where id = {id}) as \"Value\"").SingleAsync(ct).ConfigureAwait(false);
                return Result.Failure(exists
                    ? Error.Conflict("api_client.revoked", "That key was revoked; make a new one.")
                    : Error.NotFound("api_client.not_found", "There's no such key."));
            }

            await AuditAsync(action, id, ct, detail).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    // stored: the client's last day as it is now, which may stay as it is even once past.
    private Error? Check(ApiClientInput input, DateOnly? stored)
    {
        if (input.ExpiresOn is { } last && last != stored && (last < Today || last > Today.AddDays(MaxDaysAhead)))
        {
            return Error.Validation("api_client.expires", "A key's last day is today or later, and at most three years away.",
                arguments: new Dictionary<string, object>(StringComparer.Ordinal) { ["years"] = 3 });
        }

        if (input.Name?.Trim() is not { Length: > 0 and <= 200 })
        {
            return Error.Validation("api_client.name", "Say who the key is for, in up to 200 characters.");
        }

        if (input.ContactEmail?.Trim() is { Length: > 0 } email && (email.Length > 254 || !email.Contains('@', StringComparison.Ordinal)))
        {
            return Error.Validation("api_client.contact", "A contact email, if given, needs to be an email address.");
        }

        if (input.Scopes is not { Count: > 0 } scopes || scopes.Any(s => !ApiScopes.All.Contains(s, StringComparer.Ordinal)))
        {
            return Error.Validation("api_client.scopes", "Choose at least one thing the key can read.");
        }

        if (input.RatePerMinute is not (>= 1 and <= 6000))
        {
            return Error.Validation("api_client.rate", "A limit of 1 to 6,000 calls a minute.");
        }

        if (input.AllowedOrigins is { } origins && (origins.Count(o => !string.IsNullOrWhiteSpace(o)) > MaxOrigins
            || origins.Where(o => !string.IsNullOrWhiteSpace(o)).Any(o => Origin(o) is null)))
        {
            return Error.Validation("api_client.origins", $"Up to {MaxOrigins} sites, each like https://library.example.org (or http://localhost), with no path.",
                arguments: new Dictionary<string, object>(StringComparer.Ordinal) { ["max"] = MaxOrigins });
        }

        return null;
    }

    /// <summary>An origin as browsers send it: scheme, host and port, lowercase, no path; https, or http for localhost.</summary>
    public static string? Origin(string text) => WebOrigin.Normalise(text);

    private static string[] Origins(IReadOnlyList<string>? origins) =>
        [.. (origins ?? []).Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => Origin(o)!).Distinct(StringComparer.Ordinal)];

    private static string NewSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private static ApiClientView View(ApiClientRecord r) =>
        new(r.Id, r.Name, r.ClientId, r.Scopes, r.RatePerMinute, r.AllowedOrigins, r.ContactEmail, r.IsEnabled, r.CreatedAt, r.KeyRotatedAt, r.RevokedAt, r.ExpiresOn);

    private static (string Key, string Value)[] ExpiryDetail(DateOnly? expires) =>
        [("expires_on", expires?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "never")];

    private Task AuditAsync(string action, Guid id, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "api_client",
            SubjectIds = [id],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);
}

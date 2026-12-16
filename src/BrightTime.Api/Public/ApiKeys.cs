using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Traffic;
using BrightTime.Modules.Platform.Clients;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Caching.Memory;

namespace BrightTime.Api.Public;

/// <summary>
/// The scope a public route needs when it's called with a partner's key (D149). A public route
/// without one refuses keyed calls: a key reaches what its scopes name, and nothing else under
/// <c>/public</c> (the showcase, portfolios, badges, reports and surveys stay anonymous-only).
/// </summary>
public sealed record ApiScope(string Scope)
{
    /// <summary>Any key may call it: what the tenant is.</summary>
    public const string Any = "*";
}

public static class ApiScopeExtensions
{
    public static TBuilder RequireApiScope<TBuilder>(this TBuilder builder, string scope)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new ApiScope(scope));
}

/// <summary>
/// Partners' keys on <c>/api/v1/public</c> (D149). A call without <see cref="Header"/> is
/// anonymous, as it always was, limited by its network. A call with one must carry a key this
/// county issued, enabled and not revoked (else 401 <c>api_client.invalid</c>), not run out (else
/// 401 <c>api_client.expired</c>, D205: told only to a caller holding the whole key; within
/// <see cref="SunsetWithinDays"/> days of its last day each answer says when it stops, in
/// <see cref="SunsetHeader"/>, D206), whose scopes cover
/// the route (else 403 <c>api_client.scope</c>), from one of its origins if it lists any (else 403
/// <c>api_client.origin</c>); then it's limited at the client's own rate. Every public call is
/// counted for the traffic page, by client, minute, route and status class.
/// </summary>
/// <remarks>
/// A client's row is cached for <see cref="CacheFor"/>, unknown ids too, so a changed client
/// takes effect here within that; changes made through this host take effect at once.
/// </remarks>
public sealed class ApiKeyMiddleware(RequestDelegate next, ApiTrafficCounter counter, IMemoryCache cache, IClock clock)
{
    public const string Header = "X-Api-Key";
    public const string ItemKey = "brighttime.api_client";
    public const string LimitHeader = "X-RateLimit-Limit";

    /// <summary>When a key stops, as an HTTP date (RFC 8594), on a keyed call near its last day (D206).</summary>
    public const string SunsetHeader = "Sunset";

    /// <summary>How near its last day a key's calls carry <see cref="SunsetHeader"/>: as near as the county is warned.</summary>
    public const int SunsetWithinDays = Modules.Platform.Contracts.ApiKeyExpiry.ReminderDays;
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private static readonly PathString Public = "/api/v1/public";

    public async Task InvokeAsync(HttpContext context, ITenantContext tenant, ApiClients clients)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(clients);
        if (!context.Request.Path.StartsWithSegments(Public, StringComparison.OrdinalIgnoreCase) || !tenant.IsResolved)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        Guid tenantId = tenant.TenantId.Value;
        string endpoint = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(unmatched)";
        DateTimeOffset now = clock.UtcNow;
        ApiClientIdentity? client = null;
        if (context.Request.Headers.TryGetValue(Header, out Microsoft.Extensions.Primitives.StringValues sent))
        {
            client = await VerifyAsync(sent.ToString(), tenantId, clients, context.RequestAborted).ConfigureAwait(false);
            if (client is null)
            {
                counter.Count(tenantId, null, now, endpoint, StatusCodes.Status401Unauthorized);
                await ApiProblems.From(new Error(ErrorKind.Unauthenticated, "api_client.invalid", "That API key isn't one this county issued, or it was disabled or revoked."))
                    .ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            DateOnly today = clock.TodayIn(tenant.TimeZone);
            if (ApiClients.HasRunOut(client.ExpiresOn, today))
            {
                counter.Count(tenantId, client.Id, now, endpoint, StatusCodes.Status401Unauthorized);
                string last = client.ExpiresOn!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                await ApiProblems.From(new Error(ErrorKind.Unauthenticated, "api_client.expired", $"That API key ran out after {last}; ask the county for a new date.",
                        Arguments: new Dictionary<string, object>(StringComparer.Ordinal) { ["date"] = last }))
                    .ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            if (Refusal(context, client) is { } refused)
            {
                counter.Count(tenantId, client.Id, now, endpoint, StatusCodes.Status403Forbidden);
                await ApiProblems.From(refused).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            context.Items[ItemKey] = client;
            context.Response.Headers[LimitHeader] = client.RatePerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (client.ExpiresOn is { } lastDay && lastDay.DayNumber - today.DayNumber <= SunsetWithinDays)
            {
                context.Response.Headers[SunsetHeader] = ApiClients.StopsAt(lastDay, tenant.TimeZone).ToString("r", System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        int status = StatusCodes.Status500InternalServerError;
        try
        {
            await next(context).ConfigureAwait(false);
            status = context.Response.StatusCode;
        }
        finally
        {
            counter.Count(tenantId, client?.Id, now, endpoint, status);
        }
    }

    /// <summary>The client a request's key checked out as, if it sent one.</summary>
    public static ApiClientIdentity? ClientOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(ItemKey, out object? found) ? found as ApiClientIdentity : null;
    }

    /// <summary>Drops a client's cached row here, so a change made through this host takes effect at once.</summary>
    public static void Forget(IMemoryCache cache, Guid tenantId, string clientId)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(clientId);
        cache.Remove(CacheKey(tenantId, clientId));
    }

    private async Task<ApiClientIdentity?> VerifyAsync(string key, Guid tenantId, ApiClients clients, CancellationToken ct)
    {
        if (!ApiClients.TrySplit(key, out string clientId, out string secret))
        {
            return null;
        }

        string cacheKey = CacheKey(tenantId, clientId);
        if (!cache.TryGetValue(cacheKey, out CachedClient? cached) || cached is null)
        {
            cached = new CachedClient(await clients.LookupAsync(clientId, ct).ConfigureAwait(false));
            cache.Set(cacheKey, cached, CacheFor);
        }

        return ApiClients.Verify(cached.Record, secret);
    }

    private static Error? Refusal(HttpContext context, ApiClientIdentity client)
    {
        string? scope = context.GetEndpoint()?.Metadata.GetMetadata<ApiScope>()?.Scope;
        if (scope is null || (scope != ApiScope.Any && !client.Scopes.Contains(scope, StringComparer.Ordinal)))
        {
            return Error.Forbidden("api_client.scope", "This key's scopes don't cover that.",
                new Dictionary<string, object>(StringComparer.Ordinal) { ["scope"] = scope ?? "none" });
        }

        string? origin = context.Request.Headers.Origin;
        if (origin is { Length: > 0 } && client.AllowedOrigins.Count > 0
            && !client.AllowedOrigins.Contains(ApiClients.Origin(origin) ?? string.Empty, StringComparer.Ordinal))
        {
            return Error.Forbidden("api_client.origin", "This key isn't for that site.");
        }

        return null;
    }

    private static string CacheKey(Guid tenantId, string clientId) =>
        "api-client:" + tenantId.ToString("N") + ":" + clientId.ToLowerInvariant();

    private sealed record CachedClient(ApiClientRecord? Record);
}


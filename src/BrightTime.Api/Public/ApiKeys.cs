using System.Collections.Concurrent;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Contracts;
using BrightTime.Modules.Integrations.Traffic;
using BrightTime.Modules.Platform.Clients;
using BrightTime.SharedKernel.Ids;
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
/// county issued, enabled and not revoked (else 401 <c>api_client.invalid</c>), whose scopes cover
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

            if (Refusal(context, client) is { } refused)
            {
                counter.Count(tenantId, client.Id, now, endpoint, StatusCodes.Status403Forbidden);
                await ApiProblems.From(refused).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            context.Items[ItemKey] = client;
            context.Response.Headers[LimitHeader] = client.RatePerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

/// <summary>
/// Public calls counted in memory until <see cref="ApiTrafficFlusher"/> adds them to
/// <c>integration.api_request_metric</c> (D149). Keys are bounded: tenants, clients, minutes since
/// the last flush, route patterns and five status classes.
/// </summary>
public sealed class ApiTrafficCounter
{
    private ConcurrentDictionary<(Guid Tenant, Guid? Client, DateTimeOffset Minute, string Endpoint, short Class), int> _counts = new();

    public void Count(Guid tenantId, Guid? clientId, DateTimeOffset at, string endpoint, int status)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        DateTimeOffset minute = new(at.UtcTicks - (at.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
        _counts.AddOrUpdate((tenantId, clientId, minute, endpoint, ApiStatusClasses.Of(status)), 1, (_, n) => n + 1);
    }

    /// <summary>What's been counted since the last take, by tenant; counting goes on into a fresh set.</summary>
    public IReadOnlyDictionary<Guid, List<ApiRequestCount>> Take()
    {
        ConcurrentDictionary<(Guid Tenant, Guid? Client, DateTimeOffset Minute, string Endpoint, short Class), int> taken = Interlocked.Exchange(ref _counts, new());
        return taken.GroupBy(c => c.Key.Tenant).ToDictionary(
            g => g.Key,
            g => g.Select(c => new ApiRequestCount(c.Key.Client, c.Key.Minute, c.Key.Endpoint, c.Key.Class, c.Value)).ToList());
    }
}

/// <summary>
/// Adds the counted public calls to each tenant's rows every <c>PublicApi:FlushSeconds</c> (15 by
/// default) and on shutdown, and forgets rows older than <see cref="ApiRequestMetrics.KeepDays"/>
/// days once an hour. Counts that can't be written are dropped, with a log line.
/// </summary>
public sealed partial class ApiTrafficFlusher(ApiTrafficCounter counter, IServiceScopeFactory scopes, IClock clock, IConfiguration configuration, ILogger<ApiTrafficFlusher> logger)
    : BackgroundService
{
    // Never disposed: the host can dispose this service before its last flush at shutdown, and a
    // semaphore that never hands out its wait handle holds nothing to release.
#pragma warning disable CA2213
    private readonly SemaphoreSlim _gate = new(1, 1);
#pragma warning restore CA2213
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _pruned = new();

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach ((Guid tenantId, List<ApiRequestCount> counts) in counter.Take())
            {
                try
                {
                    await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                    scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenantId), TimeZoneInfo.Utc, Locale.Default);
                    ApiRequestMetrics metrics = scope.ServiceProvider.GetRequiredService<ApiRequestMetrics>();
                    await metrics.AddAsync(counts, cancellationToken).ConfigureAwait(false);
                    DateTimeOffset now = clock.UtcNow;
                    if (!_pruned.TryGetValue(tenantId, out DateTimeOffset last) || now - last > TimeSpan.FromHours(1))
                    {
                        await metrics.PruneAsync(cancellationToken).ConfigureAwait(false);
                        _pruned[tenantId] = now;
                    }
                }
#pragma warning disable CA1031 // A tenant's counts failing to write must not stop the others', nor the host.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    LogFailed(logger, tenantId, counts.Sum(c => c.Count), ex.GetType().Name);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan every = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("PublicApi:FlushSeconds", 15), 1, 300));
        using PeriodicTimer timer = new(every);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await FlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: StopAsync flushes what's left.
        }
    }

    [LoggerMessage(EventId = 4901, Level = LogLevel.Warning, Message = "Writing {Count} public API request counts failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, int count, string exception);
}

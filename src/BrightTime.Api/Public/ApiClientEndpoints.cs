using System.Security.Claims;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Integrations.Traffic;
using BrightTime.Modules.Platform.Clients;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Caching.Memory;

namespace BrightTime.Api.Public;

/// <summary>A client with its last day's traffic.</summary>
public sealed record ApiClientRow(ApiClientView Client, ApiClientTraffic? LastDay);

/// <summary>The county's clients, and the last day's calls made without a key.</summary>
public sealed record ApiClientsPage(IReadOnlyList<ApiClientRow> Clients, ApiClientTraffic? Anonymous);

/// <summary>
/// Partners' keys for the public API (D149), for whoever holds <c>api_clients.manage</c>: the
/// county's organisers and platform admins. A key is in the response that makes or rotates it,
/// and nowhere after.
/// </summary>
public static class ApiClientEndpoints
{
    public static RouteGroupBuilder MapApiClientEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        RouteGroupBuilder clients = api.MapGroup("/organiser/api-clients").RequireAuthorization();
        clients.MapGet("", ListAsync).Produces<ApiClientsPage>();
        clients.MapPost("", CreateAsync).Produces<ApiClientIssued>(StatusCodes.Status201Created);
        clients.MapPut("/{clientId:guid}", SaveAsync).Produces(StatusCodes.Status204NoContent);
        clients.MapPost("/{clientId:guid}/rotate", RotateAsync).Produces<ApiClientIssued>();
        clients.MapPost("/{clientId:guid}/disable", (Guid clientId, ClaimsPrincipal user, ApiClients store, ITenantContext tenant, IMemoryCache cache, CancellationToken ct) =>
            ChangeAsync(clientId, user, store, tenant, cache, s => s.SetEnabledAsync(clientId, false, ct), ct)).Produces(StatusCodes.Status204NoContent);
        clients.MapPost("/{clientId:guid}/enable", (Guid clientId, ClaimsPrincipal user, ApiClients store, ITenantContext tenant, IMemoryCache cache, CancellationToken ct) =>
            ChangeAsync(clientId, user, store, tenant, cache, s => s.SetEnabledAsync(clientId, true, ct), ct)).Produces(StatusCodes.Status204NoContent);
        clients.MapPost("/{clientId:guid}/revoke", (Guid clientId, ClaimsPrincipal user, ApiClients store, ITenantContext tenant, IMemoryCache cache, CancellationToken ct) =>
            ChangeAsync(clientId, user, store, tenant, cache, s => s.RevokeAsync(clientId, ct), ct)).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    /// <summary>Every client, live first, with what each did in the last 24 hours.</summary>
    public static async Task<ApiClientsPage> PageAsync(ApiClients store, ApiRequestMetrics metrics, IClock clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(clock);
        IReadOnlyList<ApiClientView> all = await store.ListAsync(ct).ConfigureAwait(false);
        Dictionary<Guid, ApiClientTraffic> traffic = [];
        ApiClientTraffic? anonymous = null;
        foreach (ApiClientTraffic t in await metrics.SinceAsync(clock.UtcNow.AddHours(-24), ct).ConfigureAwait(false))
        {
            if (t.ClientId is { } id)
            {
                traffic[id] = t;
            }
            else
            {
                anonymous = t;
            }
        }

        return new ApiClientsPage([.. all.Select(c => new ApiClientRow(c, traffic.GetValueOrDefault(c.Id)))], anonymous);
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, ApiClients store, ApiRequestMetrics metrics, IClock clock, CancellationToken ct) =>
        Manager(user) ?? Results.Ok(await PageAsync(store, metrics, clock, ct).ConfigureAwait(false));

    private static async Task<IResult> CreateAsync(ApiClientInput body, ClaimsPrincipal user, ApiClients store, HttpContext http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(http);
        if (Manager(user) is { } refused)
        {
            return refused;
        }

        Result<ApiClientIssued> made = await store.CreateAsync(body, new UserId(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user.")), ct)
            .ConfigureAwait(false);
        if (!made.IsSuccess)
        {
            return ApiProblems.From(made.Error);
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.Created($"/api/v1/organiser/api-clients/{made.Value.Client.Id}", made.Value);
    }

    private static async Task<IResult> SaveAsync(
        Guid clientId, ApiClientInput body, ClaimsPrincipal user, ApiClients store, ITenantContext tenant, IMemoryCache cache, CancellationToken ct) =>
        await ChangeAsync(clientId, user, store, tenant, cache, s => s.SaveAsync(clientId, body, ct), ct).ConfigureAwait(false);

    private static async Task<IResult> RotateAsync(Guid clientId, ClaimsPrincipal user, ApiClients store, ITenantContext tenant, IMemoryCache cache, HttpContext http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(http);
        if (Manager(user) is { } refused)
        {
            return refused;
        }

        Result<ApiClientIssued> rotated = await store.RotateAsync(clientId, ct).ConfigureAwait(false);
        if (!rotated.IsSuccess)
        {
            return ApiProblems.From(rotated.Error);
        }

        ApiKeyMiddleware.Forget(cache, tenant.TenantId.Value, rotated.Value.Client.ClientId);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(rotated.Value);
    }

    private static async Task<IResult> ChangeAsync(
        Guid clientId, ClaimsPrincipal user, ApiClients store, ITenantContext tenant, IMemoryCache cache, Func<ApiClients, Task<Result>> change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (Manager(user) is { } refused)
        {
            return refused;
        }

        Result changed = await change(store).ConfigureAwait(false);
        if (!changed.IsSuccess)
        {
            return ApiProblems.From(changed.Error);
        }

        if (await store.FindAsync(clientId, ct).ConfigureAwait(false) is { } client)
        {
            ApiKeyMiddleware.Forget(cache, tenant.TenantId.Value, client.ClientId);
        }

        return Results.NoContent();
    }

    private static IResult? Manager(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.ApiClients.Manage)
            ? null
            : ApiProblems.From(Error.Forbidden("api_client.forbidden", "The county's organisers look after the public API's keys."));
}

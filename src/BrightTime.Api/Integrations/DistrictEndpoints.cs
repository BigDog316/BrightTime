using System.Security.Claims;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Integrations.OneRoster;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Integrations;

/// <summary>The county's district connections, and whether it has them switched on at all.</summary>
public sealed record DistrictConnectionsPage(bool IsOn, IReadOnlyList<DistrictConnectionView> Connections);

/// <summary>
/// District connections (D158, plan/05), for whoever holds <c>district_connection.configure</c>:
/// the county's network organisers and platform admins. Created switched off; switched on only
/// with a current agreement, a purpose and fields, by someone other than whoever last changed it.
/// A OneRoster connection that's on syncs each night, and on <c>POST …/sync</c>; its runs are at
/// <c>GET …/runs</c> (D160). One that's off can have everything it holds about students removed,
/// on <c>POST …/purge</c> (D161).
/// </summary>
public static class DistrictEndpoints
{
    public static RouteGroupBuilder MapDistrictEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        RouteGroupBuilder districts = api.MapGroup("/organiser/district-connections").RequireAuthorization();
        districts.MapGet("", ListAsync).Produces<DistrictConnectionsPage>();
        districts.MapPost("", CreateAsync).Produces<DistrictConnectionView>(StatusCodes.Status201Created);
        districts.MapGet("/{connectionId:guid}", FindAsync).Produces<DistrictConnectionView>();
        districts.MapPut("/{connectionId:guid}", (Guid connectionId, DistrictConnectionInput body, ClaimsPrincipal user, DistrictConnections store, CancellationToken ct) =>
            ChangeAsync(user, actor => store.SaveAsync(connectionId, body, actor, ct))).Produces(StatusCodes.Status204NoContent);
        districts.MapPost("/{connectionId:guid}/enable", (Guid connectionId, ClaimsPrincipal user, DistrictConnections store, CancellationToken ct) =>
            ChangeAsync(user, actor => store.EnableAsync(connectionId, actor, ct))).Produces(StatusCodes.Status204NoContent);
        districts.MapPost("/{connectionId:guid}/disable", (Guid connectionId, ClaimsPrincipal user, DistrictConnections store, CancellationToken ct) =>
            ChangeAsync(user, actor => store.DisableAsync(connectionId, actor, ct))).Produces(StatusCodes.Status204NoContent);
        districts.MapPost("/{connectionId:guid}/sync", SyncAsync).Produces(StatusCodes.Status202Accepted);
        districts.MapGet("/{connectionId:guid}/runs", RunsAsync).Produces<IReadOnlyList<RosterRunView>>();
        districts.MapPost("/{connectionId:guid}/purge", PurgeAsync).Produces(StatusCodes.Status202Accepted);
        return api;
    }

    private static async Task<IResult> SyncAsync(Guid connectionId, ClaimsPrincipal user, DistrictConnections store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (Configurer(user) is { } refused)
        {
            return refused;
        }

        Result asked = await store.RequestSyncAsync(connectionId, Actor(user), ct).ConfigureAwait(false);
        return asked.IsSuccess
            ? Results.Accepted($"/api/v1/organiser/district-connections/{connectionId}/runs")
            : ApiProblems.From(asked.Error);
    }

    private static async Task<IResult> PurgeAsync(Guid connectionId, ClaimsPrincipal user, DistrictConnections store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (Configurer(user) is { } refused)
        {
            return refused;
        }

        Result asked = await store.RequestPurgeAsync(connectionId, Actor(user), ct).ConfigureAwait(false);
        return asked.IsSuccess ? Results.Accepted($"/api/v1/organiser/district-connections/{connectionId}") : ApiProblems.From(asked.Error);
    }

    private static async Task<IResult> RunsAsync(Guid connectionId, ClaimsPrincipal user, DistrictConnections store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (Configurer(user) is { } refused)
        {
            return refused;
        }

        return await store.FindAsync(connectionId, ct).ConfigureAwait(false) is null
            ? ApiProblems.From(Error.NotFound("district.not_found", "There's no such district connection."))
            : Results.Ok(await store.RunsAsync(connectionId, 20, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, DistrictConnections store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Configurer(user) ?? Results.Ok(new DistrictConnectionsPage(
            await store.IsOnAsync(ct).ConfigureAwait(false), await store.ListAsync(ct).ConfigureAwait(false)));
    }

    private static async Task<IResult> FindAsync(Guid connectionId, ClaimsPrincipal user, DistrictConnections store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (Configurer(user) is { } refused)
        {
            return refused;
        }

        return await store.FindAsync(connectionId, ct).ConfigureAwait(false) is { } found
            ? Results.Ok(found)
            : ApiProblems.From(Error.NotFound("district.not_found", "There's no such district connection."));
    }

    private static async Task<IResult> CreateAsync(DistrictConnectionInput body, ClaimsPrincipal user, DistrictConnections store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(store);
        if (Configurer(user) is { } refused)
        {
            return refused;
        }

        Result<DistrictConnectionView> made = await store.CreateAsync(body, Actor(user), ct).ConfigureAwait(false);
        return made.IsSuccess
            ? Results.Created($"/api/v1/organiser/district-connections/{made.Value.Id}", made.Value)
            : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> ChangeAsync(ClaimsPrincipal user, Func<UserId, Task<Result>> change)
    {
        if (Configurer(user) is { } refused)
        {
            return refused;
        }

        Result changed = await change(Actor(user)).ConfigureAwait(false);
        return changed.IsSuccess ? Results.NoContent() : ApiProblems.From(changed.Error);
    }

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));

    private static IResult? Configurer(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Districts.Configure)
            ? null
            : ApiProblems.From(Error.Forbidden("district.forbidden", "The county's organisers look after district connections."));
}

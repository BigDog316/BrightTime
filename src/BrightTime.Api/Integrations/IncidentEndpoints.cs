using System.Security.Claims;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Integrations.Incidents;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Integrations;

/// <summary>Opening an incident: what's known, and the districts whose students' data is involved.</summary>
public sealed record OpenIncidentRequest(IncidentInput Incident, IReadOnlyList<Guid>? ConnectionIds);

/// <summary>Districts to add to an incident.</summary>
public sealed record IncidentDistrictsRequest(IReadOnlyList<Guid>? ConnectionIds);

/// <summary>How a district was told without the email: a call, a letter.</summary>
public sealed record ToldByHandRequest(string? Note);

/// <summary>What came of an incident, to close it.</summary>
public sealed record CloseIncidentRequest(string? Note);

/// <summary>
/// The register of security incidents (D165, plan/05), for whoever holds <c>incident.manage</c>:
/// the county's network organisers and platform admins. Each district on an incident is to be
/// told within the county's clock of discovery (seven days in New York); a notice is drafted by
/// one person and approved by another, and approving it sends it. And, for everyone signed in,
/// the families' notices they were sent (<c>GET /me/security-notices</c>).
/// </summary>
public static class IncidentEndpoints
{
    public static RouteGroupBuilder MapIncidentEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        RouteGroupBuilder incidents = api.MapGroup("/organiser/incidents").RequireAuthorization();
        incidents.MapGet("", ListAsync).Produces<IReadOnlyList<IncidentListItem>>();
        incidents.MapPost("", OpenAsync).Produces<IncidentView>(StatusCodes.Status201Created);
        incidents.MapGet("/{incidentId:guid}", FindAsync).Produces<IncidentView>();
        incidents.MapPut("/{incidentId:guid}", (Guid incidentId, IncidentInput body, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct) =>
            ChangeAsync(user, actor => store.SaveAsync(incidentId, body, actor, ct))).Produces(StatusCodes.Status204NoContent);
        incidents.MapPost("/{incidentId:guid}/districts", (Guid incidentId, IncidentDistrictsRequest body, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct) =>
            ChangeAsync(user, actor => store.AddDistrictsAsync(incidentId, body?.ConnectionIds ?? [], actor, ct))).Produces(StatusCodes.Status204NoContent);
        incidents.MapDelete("/{incidentId:guid}/districts/{connectionId:guid}", (Guid incidentId, Guid connectionId, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct) =>
            ChangeAsync(user, actor => store.RemoveDistrictAsync(incidentId, connectionId, actor, ct))).Produces(StatusCodes.Status204NoContent);
        incidents.MapPost("/{incidentId:guid}/districts/{connectionId:guid}/told", (Guid incidentId, Guid connectionId, ToldByHandRequest body, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct) =>
            ChangeAsync(user, actor => store.MarkToldByHandAsync(incidentId, connectionId, body?.Note, actor, ct))).Produces(StatusCodes.Status204NoContent);
        incidents.MapPost("/{incidentId:guid}/notices", DraftAsync).Produces<IncidentView>(StatusCodes.Status201Created);
        incidents.MapPost("/{incidentId:guid}/notices/{noticeId:guid}/approve", (Guid incidentId, Guid noticeId, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct) =>
            ChangeAsync(user, async actor => await OnIncidentAsync(store, incidentId, noticeId, ct).ConfigureAwait(false)
                ? await store.ApproveNoticeAsync(noticeId, actor, ct).ConfigureAwait(false)
                : Result.Failure(Error.NotFound("incident.notice_not_found", "There's no such notice.")))).Produces(StatusCodes.Status204NoContent);
        incidents.MapPost("/{incidentId:guid}/close", (Guid incidentId, CloseIncidentRequest body, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct) =>
            ChangeAsync(user, actor => store.CloseAsync(incidentId, body?.Note, actor, ct))).Produces(StatusCodes.Status204NoContent);

        api.MapGet("/me/security-notices", NoticesAsync).RequireAuthorization().Produces<IReadOnlyList<SecurityNoticeItem>>();
        return api;
    }

    private static async Task<IResult> NoticesAsync(ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Results.Ok(await store.NoticesForAsync(Actor(user), ct).ConfigureAwait(false));
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, SecurityIncidents store, bool? open, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Keeper(user) ?? Results.Ok(await store.ListAsync(open ?? false, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> FindAsync(Guid incidentId, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (Keeper(user) is { } refused)
        {
            return refused;
        }

        return await store.FindAsync(incidentId, ct).ConfigureAwait(false) is { } found ? Results.Ok(found) : ApiProblems.From(NotFound());
    }

    private static async Task<IResult> OpenAsync(OpenIncidentRequest body, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (Keeper(user) is { } refused)
        {
            return refused;
        }

        if (body?.Incident is null)
        {
            return ApiProblems.From(Error.Validation("incident.title", "Give the incident a title: 5 to 200 characters."));
        }

        Result<Guid> opened = await store.OpenAsync(body.Incident, body.ConnectionIds ?? [], Actor(user), ct).ConfigureAwait(false);
        return opened.IsSuccess
            ? Results.Created($"/api/v1/organiser/incidents/{opened.Value}", await store.FindAsync(opened.Value, ct).ConfigureAwait(false))
            : ApiProblems.From(opened.Error);
    }

    private static async Task<IResult> DraftAsync(Guid incidentId, IncidentNoticeInput body, ClaimsPrincipal user, SecurityIncidents store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (Keeper(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> drafted = await store.DraftNoticeAsync(incidentId, body ?? new IncidentNoticeInput(null, null), Actor(user), ct).ConfigureAwait(false);
        return drafted.IsSuccess
            ? Results.Created($"/api/v1/organiser/incidents/{incidentId}", await store.FindAsync(incidentId, ct).ConfigureAwait(false))
            : ApiProblems.From(drafted.Error);
    }

    private static async Task<bool> OnIncidentAsync(SecurityIncidents store, Guid incidentId, Guid noticeId, CancellationToken ct) =>
        (await store.FindAsync(incidentId, ct).ConfigureAwait(false))?.Notices.Any(n => n.Id == noticeId) ?? false;

    private static async Task<IResult> ChangeAsync(ClaimsPrincipal user, Func<UserId, Task<Result>> change)
    {
        if (Keeper(user) is { } refused)
        {
            return refused;
        }

        Result changed = await change(Actor(user)).ConfigureAwait(false);
        return changed.IsSuccess ? Results.NoContent() : ApiProblems.From(changed.Error);
    }

    private static Error NotFound() => Error.NotFound("incident.not_found", "There's no such incident.");

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));

    private static IResult? Keeper(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Incidents.Manage)
            ? null
            : ApiProblems.From(Error.Forbidden("incident.forbidden", "The county's organisers keep the register of security incidents."));
}

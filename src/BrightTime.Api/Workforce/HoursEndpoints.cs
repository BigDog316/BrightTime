using System.Security.Claims;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Workforce.Gigs;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.AspNetCore.Authorization;

namespace BrightTime.Api.Workforce;

/// <summary>Hours a mentor logs or changes (D133): the day, how many minutes, what they did, and a note.</summary>
public sealed record HoursRequest(DateOnly? WorkedOn, int? Minutes, string? Activity, string? Note);

/// <summary>Rejecting hours (D133), with the reason the mentor reads.</summary>
public sealed record HoursRejectRequest(string? Reason);

/// <summary>How many entries were approved at once.</summary>
public sealed record HoursApproved(int Count);

/// <summary>
/// Hours (M6, D133). A mentor logs hours on their assignments and changes or withdraws them until
/// they're approved (<c>hours.log</c>); the organisation's programme staff and admins approve or
/// reject them (<c>hours.approve</c>), never their own.
/// </summary>
public static class HoursEndpoints
{
    public static RouteGroupBuilder MapHoursEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder mine = api.MapGroup("/me").RequireAuthorization();
        mine.MapGet("/assignments/{assignmentId:guid}/hours", MineAsync).Produces<AssignmentHours>();
        mine.MapPost("/assignments/{assignmentId:guid}/hours", LogAsync).Produces<GigCreated>(StatusCodes.Status201Created);
        mine.MapPut("/hours/{entryId:guid}", EditAsync).Produces(StatusCodes.Status204NoContent);
        mine.MapDelete("/hours/{entryId:guid}", WithdrawAsync).Produces(StatusCodes.Status204NoContent);

        RouteGroupBuilder org = api.MapGroup("/org/{orgId:guid}").RequireAuthorization();
        org.MapGet("/hours", WaitingAsync).Produces<IReadOnlyList<HoursToApprove>>();
        org.MapGet("/gig-assignments/{assignmentId:guid}/hours", ForAssignmentAsync).Produces<AssignmentHours>();
        org.MapPost("/gig-assignments/{assignmentId:guid}/hours/approve", ApproveAllAsync).Produces<HoursApproved>();
        org.MapPost("/hours/{entryId:guid}/approve", ApproveAsync).Produces(StatusCodes.Status204NoContent);
        org.MapPost("/hours/{entryId:guid}/reject", RejectAsync).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    // ---- the mentor's ------------------------------------------------------------------------

    private static async Task<IResult> MineAsync(Guid assignmentId, ClaimsPrincipal user, HoursLog hours, CancellationToken ct)
    {
        if (Mentor(user) is { } refused)
        {
            return refused;
        }

        Result<AssignmentHours> mine = await hours.MineAsync(Actor(user), assignmentId, ct);
        return mine.IsSuccess ? Results.Ok(mine.Value) : ApiProblems.From(mine.Error);
    }

    private static async Task<IResult> LogAsync(Guid assignmentId, HoursRequest body, ClaimsPrincipal user, HoursLog hours, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if ((Mentor(user) ?? Incomplete(body)) is { } refused)
        {
            return refused;
        }

        Result<Guid> logged = await hours.LogAsync(Actor(user), assignmentId, Input(body), ct);
        return logged.IsSuccess ? Results.Created($"/api/v1/me/hours/{logged.Value}", new GigCreated(logged.Value)) : ApiProblems.From(logged.Error);
    }

    private static async Task<IResult> EditAsync(Guid entryId, HoursRequest body, ClaimsPrincipal user, HoursLog hours, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return (Mentor(user) ?? Incomplete(body)) ?? Done(await hours.EditAsync(Actor(user), entryId, Input(body), ct));
    }

    private static async Task<IResult> WithdrawAsync(Guid entryId, ClaimsPrincipal user, HoursLog hours, CancellationToken ct) =>
        Mentor(user) ?? Done(await hours.WithdrawAsync(Actor(user), entryId, ct));

    // ---- the organisation's ------------------------------------------------------------------

    private static async Task<IResult> WaitingAsync(Guid orgId, ClaimsPrincipal user, IAuthorizationService authorization, HoursLog hours, CancellationToken ct) =>
        await CanApproveAsync(user, authorization, orgId) ?? Results.Ok(await hours.WaitingAsync(new OrganisationId(orgId), ct));

    private static async Task<IResult> ForAssignmentAsync(Guid orgId, Guid assignmentId, ClaimsPrincipal user, IAuthorizationService authorization, HoursLog hours, CancellationToken ct)
    {
        if (await CanApproveAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<AssignmentHours> found = await hours.ForAssignmentAsync(new OrganisationId(orgId), assignmentId, ct);
        return found.IsSuccess ? Results.Ok(found.Value) : ApiProblems.From(found.Error);
    }

    private static async Task<IResult> ApproveAllAsync(Guid orgId, Guid assignmentId, ClaimsPrincipal user, IAuthorizationService authorization, HoursLog hours, CancellationToken ct)
    {
        if (await CanApproveAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<int> approved = await hours.ApproveAllAsync(new OrganisationId(orgId), assignmentId, Actor(user), ct);
        return approved.IsSuccess ? Results.Ok(new HoursApproved(approved.Value)) : ApiProblems.From(approved.Error);
    }

    private static async Task<IResult> ApproveAsync(Guid orgId, Guid entryId, ClaimsPrincipal user, IAuthorizationService authorization, HoursLog hours, CancellationToken ct) =>
        await CanApproveAsync(user, authorization, orgId) ?? Done(await hours.ApproveAsync(new OrganisationId(orgId), entryId, Actor(user), ct));

    private static async Task<IResult> RejectAsync(Guid orgId, Guid entryId, HoursRejectRequest body, ClaimsPrincipal user, IAuthorizationService authorization, HoursLog hours, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return await CanApproveAsync(user, authorization, orgId) ?? Done(await hours.RejectAsync(new OrganisationId(orgId), entryId, body.Reason, Actor(user), ct));
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static HoursInput Input(HoursRequest body) => new(body.WorkedOn!.Value, body.Minutes!.Value, body.Activity, body.Note);

    private static IResult? Incomplete(HoursRequest body) =>
        body.WorkedOn is null ? ApiProblems.From(Error.Validation("hours.day", "Say the day the hours were worked."))
        : body.Minutes is null ? ApiProblems.From(Error.Validation("hours.minutes", "Say how many minutes."))
        : null;

    private static async Task<IResult?> CanApproveAsync(ClaimsPrincipal user, IAuthorizationService authorization, Guid orgId) =>
        (await authorization.AuthorizeAsync(user, new AuthorizationTarget { OrganisationId = new OrganisationId(orgId) },
            new OrganisationScopeRequirement(Permissions.Hours.Approve, OrganisationRoles.Staff))).Succeeded
            ? null
            : ApiProblems.From(Error.Forbidden("hours.forbidden", "Your role in this organisation doesn't cover approving hours."));

    private static IResult? Mentor(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Hours.Log)
            ? null
            : ApiProblems.From(Error.Forbidden("hours.not_mentor", "Hours are logged by people an organisation has made a mentor."));

    private static IResult Done(Result result) => result.IsSuccess ? Results.NoContent() : ApiProblems.From(result.Error!);

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

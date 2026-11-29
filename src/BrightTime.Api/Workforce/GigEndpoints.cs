using System.Security.Claims;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Workforce.Gigs;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.AspNetCore.Authorization;

namespace BrightTime.Api.Workforce;

/// <summary>Opening, pausing or closing a gig (D131): <c>open</c>, <c>paused</c> or <c>closed</c>.</summary>
public sealed record GigStatusRequest(string? Status);

/// <summary>An organisation's decision on an application (D131): <c>shortlist</c>, <c>offer</c> or <c>reject</c>, with a note the mentor sees.</summary>
public sealed record GigDecisionRequest(string? Decision, string? Note);

/// <summary>A mentor's application (D131): a note the organisation reads with their profile.</summary>
public sealed record GigApplyRequest(string? CoverNote);

/// <summary>Starting an accepted offer as an assignment (D132), on a day from 30 days ago to a year ahead.</summary>
public sealed record AssignmentStartRequest(DateOnly? StartsOn);

/// <summary>Ending an assignment (D132): <c>completed</c> or <c>ended_early</c>, on a day from its start to today, with a note.</summary>
public sealed record AssignmentEndRequest(string? Outcome, DateOnly? EndedOn, string? Note);

/// <summary>A gig, once made.</summary>
public sealed record GigCreated(Guid Id);

/// <summary>
/// The gig board (M6, D131). An organisation's admins post gigs and its staff decide on the
/// applications, each with an explainable match; mentors see open gigs with how they match, apply,
/// and answer offers. An accepted offer becomes an assignment when its gates hold (D132); its hours
/// are <see cref="HoursEndpoints"/>' (D133).
/// </summary>
public static class GigEndpoints
{
    public static RouteGroupBuilder MapGigEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder org = api.MapGroup("/org/{orgId:guid}").RequireAuthorization();
        org.MapGet("/gigs", ListAsync).Produces<IReadOnlyList<GigRow>>();
        org.MapPost("/gigs", CreateAsync).Produces<GigCreated>(StatusCodes.Status201Created);
        org.MapGet("/gigs/{gigId:guid}", GetAsync).Produces<GigView>();
        org.MapPut("/gigs/{gigId:guid}", SaveAsync).Produces(StatusCodes.Status204NoContent);
        org.MapPost("/gigs/{gigId:guid}/status", StatusAsync).Produces(StatusCodes.Status204NoContent);
        org.MapGet("/gigs/{gigId:guid}/applications", ApplicationsAsync).Produces<IReadOnlyList<GigApplicationView>>();
        org.MapPost("/gig-applications/{applicationId:guid}/decide", DecideAsync).Produces(StatusCodes.Status204NoContent);
        org.MapGet("/gigs/{gigId:guid}/assignments", AssignmentsAsync).Produces<GigAssignments>();
        org.MapPost("/gig-applications/{applicationId:guid}/start", StartAsync).Produces<GigCreated>(StatusCodes.Status201Created);
        org.MapPost("/gig-assignments/{assignmentId:guid}/resume", ResumeAsync).Produces(StatusCodes.Status204NoContent);
        org.MapPost("/gig-assignments/{assignmentId:guid}/end", EndAsync).Produces(StatusCodes.Status204NoContent);

        RouteGroupBuilder board = api.MapGroup("/gigs").RequireAuthorization();
        board.MapGet("/", BoardAsync).Produces<IReadOnlyList<MentorGig>>();
        board.MapGet("/{gigId:guid}", GigAsync).Produces<MentorGig>();
        board.MapPost("/{gigId:guid}/apply", ApplyAsync).Produces<GigCreated>(StatusCodes.Status201Created);

        RouteGroupBuilder mine = api.MapGroup("/me/gig-applications").RequireAuthorization();
        mine.MapGet("/", MineAsync).Produces<IReadOnlyList<MyGigApplication>>();
        mine.MapPost("/{applicationId:guid}/accept", AcceptAsync).Produces(StatusCodes.Status204NoContent);
        mine.MapPost("/{applicationId:guid}/decline", DeclineAsync).Produces(StatusCodes.Status204NoContent);
        mine.MapPost("/{applicationId:guid}/withdraw", WithdrawAsync).Produces(StatusCodes.Status204NoContent);

        api.MapGet("/me/assignments", MyAssignmentsAsync).RequireAuthorization().Produces<IReadOnlyList<AssignmentView>>();
        return api;
    }

    // ---- the organisation's ------------------------------------------------------------------

    private static async Task<IResult> ListAsync(Guid orgId, ClaimsPrincipal user, IAuthorizationService authorization, Gigs gigs, CancellationToken ct) =>
        await CanSeeAsync(user, authorization, orgId) ?? Results.Ok(await gigs.ForOrganisationAsync(new OrganisationId(orgId), ct));

    private static async Task<IResult> GetAsync(Guid orgId, Guid gigId, ClaimsPrincipal user, IAuthorizationService authorization, Gigs gigs, CancellationToken ct)
    {
        if (await CanSeeAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        return await gigs.GetAsync(new OrganisationId(orgId), gigId, ct) is { } gig ? Results.Ok(gig) : ApiProblems.From(Error.NotFound("gigs.no_gig", "There's no such gig."));
    }

    private static async Task<IResult> CreateAsync(Guid orgId, GigInput body, ClaimsPrincipal user, IAuthorizationService authorization, Gigs gigs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await CanPostAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<Guid> made = await gigs.SaveAsync(new OrganisationId(orgId), null, body, Actor(user), ct);
        return made.IsSuccess ? Results.Created($"/api/v1/org/{orgId}/gigs/{made.Value}", new GigCreated(made.Value)) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> SaveAsync(Guid orgId, Guid gigId, GigInput body, ClaimsPrincipal user, IAuthorizationService authorization, Gigs gigs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await CanPostAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<Guid> saved = await gigs.SaveAsync(new OrganisationId(orgId), gigId, body, Actor(user), ct);
        return saved.IsSuccess ? Results.NoContent() : ApiProblems.From(saved.Error);
    }

    private static async Task<IResult> StatusAsync(Guid orgId, Guid gigId, GigStatusRequest body, ClaimsPrincipal user, IAuthorizationService authorization, Gigs gigs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return await CanPostAsync(user, authorization, orgId)
            ?? Done(await gigs.SetStatusAsync(new OrganisationId(orgId), gigId, body.Status ?? "", ct));
    }

    private static async Task<IResult> ApplicationsAsync(Guid orgId, Guid gigId, ClaimsPrincipal user, IAuthorizationService authorization, Gigs gigs, CancellationToken ct)
    {
        if (await CanDecideAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<IReadOnlyList<GigApplicationView>> applications = await gigs.ApplicationsAsync(new OrganisationId(orgId), gigId, ct);
        return applications.IsSuccess ? Results.Ok(applications.Value) : ApiProblems.From(applications.Error);
    }

    private static async Task<IResult> DecideAsync(Guid orgId, Guid applicationId, GigDecisionRequest body, ClaimsPrincipal user, IAuthorizationService authorization, Gigs gigs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return await CanDecideAsync(user, authorization, orgId)
            ?? Done(await gigs.DecideAsync(new OrganisationId(orgId), applicationId, body.Decision ?? "", body.Note, Actor(user), ct));
    }

    private static async Task<IResult> AssignmentsAsync(Guid orgId, Guid gigId, ClaimsPrincipal user, IAuthorizationService authorization, Assignments assignments, CancellationToken ct)
    {
        if (await CanDecideAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<GigAssignments> found = await assignments.ForGigAsync(new OrganisationId(orgId), gigId, ct);
        return found.IsSuccess ? Results.Ok(found.Value) : ApiProblems.From(found.Error);
    }

    private static async Task<IResult> StartAsync(Guid orgId, Guid applicationId, AssignmentStartRequest body, ClaimsPrincipal user, IAuthorizationService authorization,
        Assignments assignments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await CanDecideAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        if (body.StartsOn is not { } starts)
        {
            return ApiProblems.From(Error.Validation("gigs.start_date", "Say the day the assignment starts."));
        }

        Result<Guid> started = await assignments.StartAsync(new OrganisationId(orgId), applicationId, starts, Actor(user), ct);
        return started.IsSuccess ? Results.Created($"/api/v1/org/{orgId}/gig-assignments/{started.Value}", new GigCreated(started.Value)) : ApiProblems.From(started.Error);
    }

    private static async Task<IResult> ResumeAsync(Guid orgId, Guid assignmentId, ClaimsPrincipal user, IAuthorizationService authorization, Assignments assignments, CancellationToken ct) =>
        await CanDecideAsync(user, authorization, orgId) ?? Done(await assignments.ResumeAsync(new OrganisationId(orgId), assignmentId, ct));

    private static async Task<IResult> EndAsync(Guid orgId, Guid assignmentId, AssignmentEndRequest body, ClaimsPrincipal user, IAuthorizationService authorization,
        Assignments assignments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await CanDecideAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        if (body.EndedOn is not { } ended)
        {
            return ApiProblems.From(Error.Validation("gigs.end_date", "Say the assignment's last day."));
        }

        return Done(await assignments.EndAsync(new OrganisationId(orgId), assignmentId, body.Outcome ?? "", ended, body.Note, Actor(user), ct));
    }

    // ---- the mentor's ------------------------------------------------------------------------

    private static async Task<IResult> BoardAsync(Guid? skill, bool? @virtual, ClaimsPrincipal user, Gigs gigs, CancellationToken ct)
    {
        if (Mentor(user) is { } refused)
        {
            return refused;
        }

        Result<IReadOnlyList<MentorGig>> board = await gigs.BoardAsync(Actor(user), skill, @virtual ?? false, ct);
        return board.IsSuccess ? Results.Ok(board.Value) : ApiProblems.From(board.Error);
    }

    private static async Task<IResult> GigAsync(Guid gigId, ClaimsPrincipal user, Gigs gigs, CancellationToken ct)
    {
        if (Mentor(user) is { } refused)
        {
            return refused;
        }

        Result<MentorGig> gig = await gigs.GigForMentorAsync(Actor(user), gigId, ct);
        return gig.IsSuccess ? Results.Ok(gig.Value) : ApiProblems.From(gig.Error);
    }

    private static async Task<IResult> ApplyAsync(Guid gigId, GigApplyRequest body, ClaimsPrincipal user, Gigs gigs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Mentor(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> applied = await gigs.ApplyAsync(Actor(user), gigId, body.CoverNote, ct);
        return applied.IsSuccess ? Results.Created($"/api/v1/me/gig-applications/{applied.Value}", new GigCreated(applied.Value)) : ApiProblems.From(applied.Error);
    }

    private static async Task<IResult> MyAssignmentsAsync(ClaimsPrincipal user, Assignments assignments, CancellationToken ct) =>
        Mentor(user) ?? Results.Ok(await assignments.MineAsync(Actor(user), ct));

    private static async Task<IResult> MineAsync(ClaimsPrincipal user, Gigs gigs, CancellationToken ct) =>
        Mentor(user) ?? Results.Ok(await gigs.MineAsync(Actor(user), ct));

    private static async Task<IResult> AcceptAsync(Guid applicationId, ClaimsPrincipal user, Gigs gigs, CancellationToken ct) =>
        Mentor(user) ?? Done(await gigs.AcceptAsync(Actor(user), applicationId, ct));

    private static async Task<IResult> DeclineAsync(Guid applicationId, ClaimsPrincipal user, Gigs gigs, CancellationToken ct) =>
        Mentor(user) ?? Done(await gigs.DeclineAsync(Actor(user), applicationId, ct));

    private static async Task<IResult> WithdrawAsync(Guid applicationId, ClaimsPrincipal user, Gigs gigs, CancellationToken ct) =>
        Mentor(user) ?? Done(await gigs.WithdrawAsync(Actor(user), applicationId, ct));

    // ---- helpers -----------------------------------------------------------------------------

    private static async Task<bool> AllowedAsync(ClaimsPrincipal user, IAuthorizationService authorization, Guid orgId, string permission, string role) =>
        (await authorization.AuthorizeAsync(user, new AuthorizationTarget { OrganisationId = new OrganisationId(orgId) }, new OrganisationScopeRequirement(permission, role))).Succeeded;

    private static async Task<IResult?> CanPostAsync(ClaimsPrincipal user, IAuthorizationService authorization, Guid orgId) =>
        await AllowedAsync(user, authorization, orgId, Permissions.Gigs.Post, OrganisationRoles.Admin)
            ? null
            : ApiProblems.From(Error.Forbidden("gigs.forbidden", "Your role in this organisation doesn't cover posting gigs."));

    private static async Task<IResult?> CanDecideAsync(ClaimsPrincipal user, IAuthorizationService authorization, Guid orgId) =>
        await AllowedAsync(user, authorization, orgId, Permissions.Gigs.Decide, OrganisationRoles.Staff)
            ? null
            : ApiProblems.From(Error.Forbidden("gigs.forbidden", "Your role in this organisation doesn't cover deciding on gig applications."));

    private static async Task<IResult?> CanSeeAsync(ClaimsPrincipal user, IAuthorizationService authorization, Guid orgId) =>
        await AllowedAsync(user, authorization, orgId, Permissions.Gigs.Post, OrganisationRoles.Admin) || await AllowedAsync(user, authorization, orgId, Permissions.Gigs.Decide, OrganisationRoles.Staff)
            ? null
            : ApiProblems.From(Error.Forbidden("gigs.forbidden", "Your role in this organisation doesn't cover its gigs."));

    private static IResult? Mentor(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Gigs.Apply)
            ? null
            : ApiProblems.From(Error.Forbidden("gigs.not_mentor", "Gigs are for people an organisation has made a mentor."));

    private static IResult Done(Result result) => result.IsSuccess ? Results.NoContent() : ApiProblems.From(result.Error!);

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

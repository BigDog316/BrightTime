using System.Security.Claims;
using BrightTime.Api.Auth;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.Rights;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Me;

/// <summary>
/// Asking about one's data (D163). <c>kind</c> is <c>export</c> (a copy, made at once) or
/// <c>correct</c> (with <c>details</c>: what's wrong) or <c>delete</c> (D164: the account, in 14
/// days). <c>childId</c> asks about a child profile, for its verified guardian.
/// </summary>
public sealed record SubjectRequestInput(string? Kind, Guid? ChildId, string? Details);

/// <summary>A county organiser's answer to a correction: what was changed, or why not.</summary>
public sealed record SubjectRequestAnswer(string? Note);

/// <summary>
/// Requests about a person's own data (D163, D164). Asking and downloading need a recent sign-in,
/// as adding a passkey does; the county's list needs <c>subject_request.fulfil</c>. Withdrawing a
/// deletion needs only a sign-in: signing in again is how someone keeps their account.
/// </summary>
public static class SubjectRequestEndpoints
{
    public static RouteGroupBuilder MapSubjectRequestEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder mine = api.MapGroup("/me/subject-requests").RequireAuthorization();
        mine.MapGet("", (ClaimsPrincipal user, SubjectRequests requests, CancellationToken ct) => requests.MineAsync(Actor(user), ct))
            .Produces<IReadOnlyList<SubjectRequestView>>();
        mine.MapPost("", AskAsync).RequireAuthorization(PasskeyEndpoints.ManagePolicy).Produces<SubjectRequestView>(StatusCodes.Status201Created);
        mine.MapGet("/{requestId:guid}/copy", DownloadAsync).RequireAuthorization(PasskeyEndpoints.ManagePolicy);
        mine.MapPost("/{requestId:guid}/withdraw", async (Guid requestId, ClaimsPrincipal user, SubjectRequests requests, CancellationToken ct) =>
            Done(await requests.WithdrawAsync(requestId, Actor(user), ct).ConfigureAwait(false))).Produces(StatusCodes.Status204NoContent);

        RouteGroupBuilder county = api.MapGroup("/organiser/subject-requests").RequireAuthorization();
        county.MapGet("", async (bool? all, ClaimsPrincipal user, SubjectRequests requests, CancellationToken ct) =>
            Fulfiller(user) ?? Results.Ok(await requests.QueueAsync(Actor(user), openOnly: all != true, ct).ConfigureAwait(false)))
            .Produces<IReadOnlyList<SubjectRequestQueueItem>>();
        county.MapPost("/{requestId:guid}/take", async (Guid requestId, ClaimsPrincipal user, SubjectRequests requests, CancellationToken ct) =>
            Fulfiller(user) ?? Done(await requests.TakeAsync(requestId, Actor(user), ct).ConfigureAwait(false))).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{requestId:guid}/complete", async (Guid requestId, SubjectRequestAnswer body, ClaimsPrincipal user, SubjectRequests requests, CancellationToken ct) =>
            Fulfiller(user) ?? Done(await requests.AnswerAsync(requestId, done: true, body?.Note, Actor(user), ct).ConfigureAwait(false))).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{requestId:guid}/reject", async (Guid requestId, SubjectRequestAnswer body, ClaimsPrincipal user, SubjectRequests requests, CancellationToken ct) =>
            Fulfiller(user) ?? Done(await requests.AnswerAsync(requestId, done: false, body?.Note, Actor(user), ct).ConfigureAwait(false))).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    private static async Task<IResult> AskAsync(
        SubjectRequestInput body, ClaimsPrincipal user, SubjectRequests requests, SubjectCopies copies,
        IEnumerable<ISubjectErasure> erasures, TokenSessions sessions, ITenantContext tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(copies);
        ArgumentNullException.ThrowIfNull(erasures);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(tenant);
        UserId me = Actor(user);
        if (body?.Kind == SubjectRequests.Export)
        {
            return Created(await copies.MakeAsync(me, body.ChildId, ct).ConfigureAwait(false));
        }

        if (body?.Kind is not (SubjectRequests.Correct or SubjectRequests.Delete))
        {
            return ApiProblems.From(Error.Validation("subject_request.kind", "Ask for a copy (export), a correction (correct) or a deletion (delete)."));
        }

        Result<UserId> subject = await requests.SubjectForAsync(me, body.ChildId, ct).ConfigureAwait(false);
        if (!subject.IsSuccess)
        {
            return ApiProblems.From(subject.Error);
        }

        if (body.Kind == SubjectRequests.Correct)
        {
            return Created(await requests.AskCorrectionAsync(subject.Value, me, body.Details, ct).ConfigureAwait(false));
        }

        // What would hold it now, so the asker can see to it in the next 14 days.
        List<string> holds = [];
        foreach (ISubjectErasure module in erasures)
        {
            holds.AddRange(await module.HoldsAsync(subject.Value, ct).ConfigureAwait(false));
        }

        Result<SubjectRequestView> asked = await requests.AskDeletionAsync(subject.Value, me, holds, ct).ConfigureAwait(false);
        if (asked.IsSuccess && subject.Value == me)
        {
            // Signed out everywhere; signing in again within the wait is how they keep the account.
            await sessions.SignOutEverywhereAsync(tenant.TenantId, me, ct).ConfigureAwait(false);
        }

        return Created(asked);
    }

    private static async Task<IResult> DownloadAsync(Guid requestId, HttpContext http, ClaimsPrincipal user, SubjectRequests requests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(requests);
        Result<SubjectCopyFile> file = await requests.DownloadAsync(requestId, Actor(user), ct).ConfigureAwait(false);
        if (!file.IsSuccess)
        {
            return ApiProblems.From(file.Error);
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.File(file.Value.Bytes, "application/zip", file.Value.FileName);
    }

    private static IResult Created(Result<SubjectRequestView> made) =>
        made.IsSuccess ? Results.Created($"/api/v1/me/subject-requests/{made.Value.Id}", made.Value) : ApiProblems.From(made.Error);

    private static IResult Done(Result done) => done.IsSuccess ? Results.NoContent() : ApiProblems.From(done.Error);

    private static IResult? Fulfiller(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.SubjectRequests.Fulfil)
            ? null
            : ApiProblems.From(Error.Forbidden("subject_request.forbidden", "The county's organisers answer requests about people's data."));

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

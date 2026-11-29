using System.Security.Claims;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Landscape.Field;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Landscape;

/// <summary>A device's observations to sync (D138): its own id, and up to 100 observations.</summary>
public sealed record ObservationBatchRequest(string? DeviceId, IReadOnlyList<ObservationInput>? Observations);

/// <summary>Moving a campaign: <c>active</c>, <c>paused</c> or <c>closed</c>.</summary>
public sealed record CampaignStatusRequest(string? Status);

/// <summary>Sending a collector to a neighbourhood (by its code), with a supervisor; both by their accounts' email.</summary>
public sealed record AssignmentRequest(string? CollectorEmail, string? Neighbourhood, string? SupervisorEmail);

/// <summary>A note: sending an assignment back, or rejecting an observation.</summary>
public sealed record FieldNoteRequest(string? Note);

/// <summary>An organiser's decision on an observation: <c>accept</c>, <c>reject</c> or <c>followup</c>, the last two with a note.</summary>
public sealed record FieldReviewRequest(string? Decision, string? Note);

/// <summary>The id of what was just made.</summary>
public sealed record FieldCreated(Guid Id);

/// <summary>
/// Field collection (M7, D138). A collector's device lists its assignments, takes an offline
/// bundle, syncs observations idempotently, adds their photos and submits the assignment; a
/// supervisor sees the assignments they supervise; the county's organisers (<c>field.review</c>)
/// run campaigns, assign collectors and review what they record.
/// </summary>
public static class FieldEndpoints
{
    /// <summary>A photo as a device sends it: the asset photo rules' limit, and a little for the request.</summary>
    private const long MaxPhotoBytes = 5 * 1024 * 1024;

    public static RouteGroupBuilder MapFieldEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder field = api.MapGroup("/field").RequireAuthorization();
        field.MapGet("/assignments", MineAsync).Produces<IReadOnlyList<AssignmentView>>();
        field.MapGet("/assignments/{assignmentId:guid}/bundle", BundleAsync).Produces<FieldBundle>();
        field.MapGet("/assignments/{assignmentId:guid}/observations", MyObservationsAsync).Produces<IReadOnlyList<ObservationView>>();
        field.MapPost("/assignments/{assignmentId:guid}/submit", SubmitAsync).Produces(StatusCodes.Status204NoContent);
        field.MapPost("/observations/batch", SyncAsync).Produces<IReadOnlyList<SyncResult>>();
        field.MapPost("/observations/{observationId:guid}/photo", PhotoAsync).Produces(StatusCodes.Status204NoContent);
        field.MapGet("/supervising", SupervisingAsync).Produces<IReadOnlyList<SupervisedAssignment>>();

        RouteGroupBuilder county = api.MapGroup("/organiser/field").RequireAuthorization();
        county.MapGet("/campaigns", CampaignsAsync).Produces<IReadOnlyList<CampaignRow>>();
        county.MapPost("/campaigns", CreateCampaignAsync).Produces<FieldCreated>(StatusCodes.Status201Created);
        county.MapGet("/campaigns/{campaignId:guid}", CampaignAsync).Produces<CampaignView>();
        county.MapPut("/campaigns/{campaignId:guid}", SaveCampaignAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/campaigns/{campaignId:guid}/status", MoveCampaignAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/campaigns/{campaignId:guid}/assignments", AssignAsync).Produces<FieldCreated>(StatusCodes.Status201Created);
        county.MapPost("/assignments/{assignmentId:guid}/accept", AcceptAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/assignments/{assignmentId:guid}/return", ReturnAsync).Produces(StatusCodes.Status204NoContent);
        county.MapGet("/review-queue", QueueAsync).Produces<IReadOnlyList<ObservationView>>();
        county.MapPost("/observations/{observationId:guid}/review", ReviewAsync).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    // ---- collectors and supervisors -------------------------------------------------------------

    private static async Task<IResult> MineAsync(ClaimsPrincipal user, FieldWork field, CancellationToken ct) =>
        Results.Ok(await field.MyAssignmentsAsync(Actor(user), ct));

    private static async Task<IResult> BundleAsync(Guid assignmentId, ClaimsPrincipal user, ITenantContext tenant, FieldWork field, CancellationToken ct) =>
        Answer(await field.BundleAsync(Actor(user), assignmentId, tenant.Locale.Code, ct));

    private static async Task<IResult> MyObservationsAsync(Guid assignmentId, ClaimsPrincipal user, FieldWork field, CancellationToken ct) =>
        Answer(await field.MyObservationsAsync(Actor(user), assignmentId, ct));

    private static async Task<IResult> SubmitAsync(Guid assignmentId, ClaimsPrincipal user, FieldWork field, CancellationToken ct) =>
        Done(await field.SubmitAsync(Actor(user), assignmentId, ct));

    private static async Task<IResult> SyncAsync(ObservationBatchRequest body, ClaimsPrincipal user, FieldWork field, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Answer(await field.SyncAsync(Actor(user), body.DeviceId, body.Observations ?? [], ct));
    }

    /// <summary>The photo's bytes as the body, <c>image/png</c> or <c>image/jpeg</c>.</summary>
    private static async Task<IResult> PhotoAsync(Guid observationId, HttpRequest request, ClaimsPrincipal user, FieldWork field, CancellationToken ct)
    {
        if (request.ContentLength is > MaxPhotoBytes)
        {
            return ApiProblems.From(Modules.Landscape.Assets.AssetPhotoRules.NotAnImage);
        }

        using MemoryStream bytes = new();
        await request.Body.CopyToAsync(bytes, ct);
        return bytes.Length is 0 or > MaxPhotoBytes
            ? ApiProblems.From(Modules.Landscape.Assets.AssetPhotoRules.NotAnImage)
            : Done(await field.AddPhotoAsync(Actor(user), observationId, bytes.ToArray(), ct));
    }

    private static async Task<IResult> SupervisingAsync(ClaimsPrincipal user, FieldWork field, CancellationToken ct) =>
        Results.Ok(await field.SupervisingAsync(Actor(user), ct));

    // ---- the county's organisers -------------------------------------------------------------

    private static async Task<IResult> CampaignsAsync(ClaimsPrincipal user, FieldWork field, CancellationToken ct) =>
        Organiser(user) ?? Results.Ok(await field.CampaignsAsync(ct));

    private static async Task<IResult> CampaignAsync(Guid campaignId, ClaimsPrincipal user, FieldWork field, CancellationToken ct)
    {
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        return await field.CampaignAsync(campaignId, ct) is { } found
            ? Results.Ok(found)
            : ApiProblems.From(Error.NotFound("field.no_campaign", "There's no such campaign."));
    }

    private static async Task<IResult> CreateCampaignAsync(CampaignInput body, ClaimsPrincipal user, FieldWork field, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> made = await field.SaveCampaignAsync(null, body, Actor(user), ct);
        return made.IsSuccess ? Results.Created($"/api/v1/organiser/field/campaigns/{made.Value}", new FieldCreated(made.Value)) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> SaveCampaignAsync(Guid campaignId, CampaignInput body, ClaimsPrincipal user, FieldWork field, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> saved = await field.SaveCampaignAsync(campaignId, body, Actor(user), ct);
        return saved.IsSuccess ? Results.NoContent() : ApiProblems.From(saved.Error);
    }

    private static async Task<IResult> MoveCampaignAsync(Guid campaignId, CampaignStatusRequest body, ClaimsPrincipal user, FieldWork field, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Organiser(user) ?? Done(await field.MoveCampaignAsync(campaignId, body.Status ?? "", ct));
    }

    private static async Task<IResult> AssignAsync(
        Guid campaignId, AssignmentRequest body, ClaimsPrincipal user, ITenantContext tenant, AccountReader accounts, IGeographyQueries geography, FieldWork field, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        UserId? collector = string.IsNullOrWhiteSpace(body.CollectorEmail) ? null : await accounts.FindByEmailAsync(tenant.TenantId, body.CollectorEmail, ct);
        UserId? supervisor = string.IsNullOrWhiteSpace(body.SupervisorEmail) ? null : await accounts.FindByEmailAsync(tenant.TenantId, body.SupervisorEmail, ct);
        Guid? hood = (await geography.GetNeighbourhoodsAsync(tenant.Locale.Code, ct))
            .FirstOrDefault(h => string.Equals(h.Code, body.Neighbourhood, StringComparison.OrdinalIgnoreCase))?.Id;
        if (collector is null)
        {
            return ApiProblems.From(Error.Validation("field.collector_unknown", "No account has that collector's email."));
        }

        if (supervisor is null)
        {
            return ApiProblems.From(Error.Validation("field.supervisor_unknown", "No account has that supervisor's email."));
        }

        if (hood is null)
        {
            return ApiProblems.From(Error.Validation("field.neighbourhood", "Choose one of the county's neighbourhoods."));
        }

        Result<Guid> made = await field.AssignAsync(campaignId, collector.Value, hood.Value, supervisor.Value, Actor(user), ct);
        return made.IsSuccess ? Results.Created($"/api/v1/field/assignments/{made.Value}", new FieldCreated(made.Value)) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> AcceptAsync(Guid assignmentId, ClaimsPrincipal user, FieldWork field, CancellationToken ct) =>
        Organiser(user) ?? Done(await field.AcceptAssignmentAsync(assignmentId, ct));

    private static async Task<IResult> ReturnAsync(Guid assignmentId, FieldNoteRequest body, ClaimsPrincipal user, FieldWork field, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Organiser(user) ?? Done(await field.ReturnAssignmentAsync(assignmentId, body.Note, ct));
    }

    private static async Task<IResult> QueueAsync(Guid? campaign, ClaimsPrincipal user, FieldWork field, CancellationToken ct) =>
        Organiser(user) ?? Results.Ok(await field.ReviewQueueAsync(campaign, ct));

    private static async Task<IResult> ReviewAsync(Guid observationId, FieldReviewRequest body, ClaimsPrincipal user, FieldWork field, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Organiser(user) ?? Done(await field.ReviewAsync(observationId, body.Decision ?? "", body.Note, Actor(user), ct));
    }

    // ---- helpers -----------------------------------------------------------------------------

    private static IResult? Organiser(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Field.Review)
            ? null
            : ApiProblems.From(Error.Forbidden("field.forbidden", "The county's organisers run field campaigns."));

    private static IResult Answer<T>(Result<T> result) => result.IsSuccess ? Results.Ok(result.Value) : ApiProblems.From(result.Error);

    private static IResult Done(Result result) => result.IsSuccess ? Results.NoContent() : ApiProblems.From(result.Error!);

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

using System.Security.Claims;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Landscape.Surveys;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Landscape;

/// <summary>Moving a survey: <c>open</c> or <c>closed</c>.</summary>
public sealed record SurveyStatusRequest(string? Status);

/// <summary>Moving a question: <c>up</c> or <c>down</c>.</summary>
public sealed record QuestionMoveRequest(string? Direction);

/// <summary>The id of the survey just begun.</summary>
public sealed record SurveyCreated(Guid Id);

/// <summary>
/// Surveys (M7, D140). Anyone answers an open resident survey under <c>/public/surveys</c>, with no
/// account; a young person (13 to 17) answers the open youth surveys under <c>/surveys</c>, once
/// each, the response not naming them; the county's organisers write surveys and read their
/// suppressed results under <c>/organiser/surveys</c>.
/// </summary>
public static class SurveyEndpoints
{
    public static RouteGroupBuilder MapSurveyEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder open = api.MapGroup("/public/surveys").AllowAnonymous();
        open.MapGet("/{surveyId:guid}", PublicFormAsync).RequireRateLimiting(Public.PublicEndpoints.RateLimit).Produces<SurveyForm>();
        open.MapPost("/{surveyId:guid}/responses", RespondAsResidentAsync).RequireRateLimiting(ApiComposition.SurveyResponseLimit).Produces(StatusCodes.Status204NoContent);

        RouteGroupBuilder youth = api.MapGroup("/surveys").RequireAuthorization();
        youth.MapGet("", OpenForMeAsync).Produces<IReadOnlyList<YouthSurvey>>();
        youth.MapGet("/{surveyId:guid}", YouthFormAsync).Produces<SurveyForm>();
        youth.MapPost("/{surveyId:guid}/responses", RespondAsYouthAsync).Produces(StatusCodes.Status204NoContent);

        RouteGroupBuilder county = api.MapGroup("/organiser/surveys").RequireAuthorization();
        county.MapGet("", SurveysAsync).Produces<IReadOnlyList<SurveyRow>>();
        county.MapPost("", CreateAsync).Produces<SurveyCreated>(StatusCodes.Status201Created);
        county.MapGet("/{surveyId:guid}", SurveyAsync).Produces<SurveyView>();
        county.MapPut("/{surveyId:guid}", SaveAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{surveyId:guid}/questions", AddQuestionAsync).Produces(StatusCodes.Status204NoContent);
        county.MapDelete("/{surveyId:guid}/questions/{key}", RemoveQuestionAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{surveyId:guid}/questions/{key}/move", MoveQuestionAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{surveyId:guid}/status", MoveAsync).Produces(StatusCodes.Status204NoContent);
        county.MapGet("/{surveyId:guid}/results", ResultsAsync).Produces<SurveyResults>();
        return api;
    }

    // ---- answering -------------------------------------------------------------------------

    private static async Task<IResult> PublicFormAsync(Guid surveyId, Surveying surveys, CancellationToken ct) =>
        await surveys.PublicFormAsync(surveyId, ct) is { } form ? Results.Ok(form) : Closed();

    private static async Task<IResult> RespondAsResidentAsync(Guid surveyId, ResponseInput body, ITenantContext tenant, Surveying surveys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(tenant);
        return Done(await surveys.RespondAsResidentAsync(surveyId, body, tenant.Locale.Code, ct));
    }

    private static async Task<IResult> OpenForMeAsync(ClaimsPrincipal user, Surveying surveys, CancellationToken ct) =>
        Results.Ok(await surveys.OpenForYouthAsync(Actor(user), ct));

    private static async Task<IResult> YouthFormAsync(Guid surveyId, Surveying surveys, CancellationToken ct) =>
        await surveys.YouthFormAsync(surveyId, ct) is { } form ? Results.Ok(form) : Closed();

    private static async Task<IResult> RespondAsYouthAsync(Guid surveyId, ResponseInput body, ClaimsPrincipal user, ITenantContext tenant, Surveying surveys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(tenant);
        return Done(await surveys.RespondAsYouthAsync(Actor(user), surveyId, body, tenant.Locale.Code, ct));
    }

    // ---- the county's organisers ----------------------------------------------------------

    private static async Task<IResult> SurveysAsync(ClaimsPrincipal user, Surveying surveys, CancellationToken ct) =>
        Author(user) ?? Results.Ok(await surveys.SurveysAsync(ct));

    private static async Task<IResult> CreateAsync(SurveyInput body, ClaimsPrincipal user, Surveying surveys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Author(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> made = await surveys.SaveAsync(null, body, Actor(user), ct);
        return made.IsSuccess ? Results.Created($"/api/v1/organiser/surveys/{made.Value}", new SurveyCreated(made.Value)) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> SurveyAsync(Guid surveyId, ClaimsPrincipal user, Surveying surveys, CancellationToken ct)
    {
        if (Author(user) is { } refused)
        {
            return refused;
        }

        return await surveys.SurveyAsync(surveyId, ct) is { } found ? Results.Ok(found) : ApiProblems.From(NoSurvey());
    }

    private static async Task<IResult> SaveAsync(Guid surveyId, SurveyInput body, ClaimsPrincipal user, Surveying surveys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Author(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> saved = await surveys.SaveAsync(surveyId, body, Actor(user), ct);
        return saved.IsSuccess ? Results.NoContent() : ApiProblems.From(saved.Error);
    }

    private static async Task<IResult> AddQuestionAsync(Guid surveyId, QuestionInput body, ClaimsPrincipal user, Surveying surveys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Author(user) ?? Done(await surveys.AddQuestionAsync(surveyId, body, ct));
    }

    private static async Task<IResult> RemoveQuestionAsync(Guid surveyId, string key, ClaimsPrincipal user, Surveying surveys, CancellationToken ct) =>
        Author(user) ?? Done(await surveys.RemoveQuestionAsync(surveyId, key, ct));

    private static async Task<IResult> MoveQuestionAsync(Guid surveyId, string key, QuestionMoveRequest body, ClaimsPrincipal user, Surveying surveys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Author(user) is { } refused)
        {
            return refused;
        }

        return body.Direction is "up" or "down"
            ? Done(await surveys.MoveQuestionAsync(surveyId, key, body.Direction == "up", ct))
            : ApiProblems.From(Error.Validation("surveys.direction", "Move a question up or down."));
    }

    private static async Task<IResult> MoveAsync(Guid surveyId, SurveyStatusRequest body, ClaimsPrincipal user, Surveying surveys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Author(user) ?? Done(await surveys.MoveAsync(surveyId, body.Status ?? "", ct));
    }

    private static async Task<IResult> ResultsAsync(Guid surveyId, ClaimsPrincipal user, Surveying surveys, CancellationToken ct)
    {
        if (!user.HasPermission(Permissions.Surveys.ViewResponses))
        {
            return ApiProblems.From(Error.Forbidden("surveys.forbidden", "The county's organisers read survey results."));
        }

        return await surveys.ResultsAsync(surveyId, ct) is { } found ? Results.Ok(found) : ApiProblems.From(NoSurvey());
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static IResult? Author(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Surveys.Author)
            ? null
            : ApiProblems.From(Error.Forbidden("surveys.forbidden", "The county's organisers write surveys."));

    private static IResult Closed() => ApiProblems.From(Error.NotFound("surveys.closed", "This survey isn't open."));

    private static Error NoSurvey() => Error.NotFound("surveys.no_survey", "There's no such survey.");

    private static IResult Done(Result result) => result.IsSuccess ? Results.NoContent() : ApiProblems.From(result.Error!);

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

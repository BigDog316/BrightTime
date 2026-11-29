using System.Security.Claims;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Workforce.Curriculum;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.AspNetCore.Authorization;

namespace BrightTime.Api.Workforce;

/// <summary>Adopting a vetted curriculum (D134), for one of the organisation's listings or in general, with a note.</summary>
public sealed record CurriculumAdoptRequest(Guid? ListingId, string? Note);

/// <summary>An organiser's decision on a submitted curriculum (D134): <c>vet</c>, <c>changes</c> or <c>reject</c>, the last two with a note.</summary>
public sealed record CurriculumDecisionRequest(string? Decision, string? Note);

/// <summary>The id of a curriculum or adoption just made.</summary>
public sealed record CurriculumCreated(Guid Id);

/// <summary>
/// The curriculum library (M6, D134). Adults with a role at an organisation, and the county's
/// organisers, read the vetted library. An organisation's admins write curricula and submit them
/// (<c>curriculum.submit</c>); its programme staff and admins adopt vetted ones (<c>curriculum.adopt</c>);
/// the county's organisers vet them and archive any (<c>curriculum.vet</c>). The county writes its
/// own in the console.
/// </summary>
public static class CurriculumEndpoints
{
    public static RouteGroupBuilder MapCurriculumEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder library = api.MapGroup("/curriculum").RequireAuthorization();
        library.MapGet("/", LibraryAsync).Produces<IReadOnlyList<CurriculumRow>>();
        library.MapGet("/{slug}", ReadAsync).Produces<CurriculumView>();

        RouteGroupBuilder org = api.MapGroup("/org/{orgId:guid}").RequireAuthorization();
        org.MapGet("/curriculum", WrittenAsync).Produces<IReadOnlyList<CurriculumRow>>();
        org.MapPost("/curriculum", CreateAsync).Produces<CurriculumCreated>(StatusCodes.Status201Created);
        org.MapGet("/curriculum/{curriculumId:guid}", GetAsync).Produces<CurriculumView>();
        org.MapPut("/curriculum/{curriculumId:guid}", SaveAsync).Produces(StatusCodes.Status204NoContent);
        org.MapDelete("/curriculum/{curriculumId:guid}", DeleteAsync).Produces(StatusCodes.Status204NoContent);
        org.MapPost("/curriculum/{curriculumId:guid}/submit", SubmitAsync).Produces(StatusCodes.Status204NoContent);
        org.MapPost("/curriculum/{curriculumId:guid}/archive", ArchiveAsync).Produces(StatusCodes.Status204NoContent);
        org.MapPost("/curriculum/{curriculumId:guid}/adopt", AdoptAsync).Produces<CurriculumCreated>(StatusCodes.Status201Created);
        org.MapGet("/curriculum-adoptions", AdoptionsAsync).Produces<IReadOnlyList<AdoptionView>>();
        org.MapDelete("/curriculum-adoptions/{adoptionId:guid}", UnadoptAsync).Produces(StatusCodes.Status204NoContent);

        RouteGroupBuilder county = api.MapGroup("/organiser/curriculum").RequireAuthorization();
        county.MapGet("/", CountyAsync).Produces<IReadOnlyList<CurriculumRow>>();
        county.MapGet("/{curriculumId:guid}", CountyGetAsync).Produces<CurriculumView>();
        county.MapPost("/{curriculumId:guid}/vet", DecideAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{curriculumId:guid}/archive", CountyArchiveAsync).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    // ---- readers -----------------------------------------------------------------------------

    private static async Task<IResult> LibraryAsync(ClaimsPrincipal user, CurriculumLibrary library, CancellationToken ct) =>
        Answer(await library.LibraryAsync(Actor(user), user.HasPermission(Permissions.Curriculum.Vet), ct));

    private static async Task<IResult> ReadAsync(string slug, ClaimsPrincipal user, CurriculumLibrary library, CancellationToken ct) =>
        Answer(await library.ReadAsync(Actor(user), user.HasPermission(Permissions.Curriculum.Vet), slug, ct));

    // ---- an organisation's authors -----------------------------------------------------------

    private static async Task<IResult> WrittenAsync(Guid orgId, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct) =>
        await AuthorAsync(user, authorization, orgId) ?? Results.Ok(await library.WrittenByAsync(new OrganisationId(orgId), ct));

    private static async Task<IResult> CreateAsync(Guid orgId, CurriculumInput body, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await AuthorAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<Guid> made = await library.SaveAsync(new OrganisationId(orgId), null, body, Actor(user), ct);
        return made.IsSuccess ? Results.Created($"/api/v1/org/{orgId}/curriculum/{made.Value}", new CurriculumCreated(made.Value)) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> GetAsync(Guid orgId, Guid curriculumId, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct)
    {
        if (await AuthorAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        CurriculumView? found = await library.GetAsync(new OrganisationId(orgId), curriculumId, ct);
        return found is null ? ApiProblems.From(Error.NotFound("curriculum.no_curriculum", "There's no such curriculum.")) : Results.Ok(found);
    }

    private static async Task<IResult> SaveAsync(Guid orgId, Guid curriculumId, CurriculumInput body, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await AuthorAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<Guid> saved = await library.SaveAsync(new OrganisationId(orgId), curriculumId, body, Actor(user), ct);
        return saved.IsSuccess ? Results.NoContent() : ApiProblems.From(saved.Error);
    }

    private static async Task<IResult> DeleteAsync(Guid orgId, Guid curriculumId, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct) =>
        await AuthorAsync(user, authorization, orgId) ?? Done(await library.DeleteAsync(new OrganisationId(orgId), curriculumId, ct));

    private static async Task<IResult> SubmitAsync(Guid orgId, Guid curriculumId, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct) =>
        await AuthorAsync(user, authorization, orgId) ?? Done(await library.SubmitAsync(new OrganisationId(orgId), curriculumId, Actor(user), ct));

    private static async Task<IResult> ArchiveAsync(Guid orgId, Guid curriculumId, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct) =>
        await AuthorAsync(user, authorization, orgId) ?? Done(await library.ArchiveAsync(new OrganisationId(orgId), curriculumId, Actor(user), ct));

    // ---- adopting ----------------------------------------------------------------------------

    private static async Task<IResult> AdoptAsync(Guid orgId, Guid curriculumId, CurriculumAdoptRequest body, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await AdopterAsync(user, authorization, orgId) is { } refused)
        {
            return refused;
        }

        Result<Guid> made = await library.AdoptAsync(new OrganisationId(orgId), curriculumId, body.ListingId, body.Note, Actor(user), ct);
        return made.IsSuccess ? Results.Created($"/api/v1/org/{orgId}/curriculum-adoptions/{made.Value}", new CurriculumCreated(made.Value)) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> AdoptionsAsync(Guid orgId, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct) =>
        await AdopterAsync(user, authorization, orgId) ?? Results.Ok(await library.AdoptionsAsync(new OrganisationId(orgId), ct));

    private static async Task<IResult> UnadoptAsync(Guid orgId, Guid adoptionId, ClaimsPrincipal user, IAuthorizationService authorization, CurriculumLibrary library, CancellationToken ct) =>
        await AdopterAsync(user, authorization, orgId) ?? Done(await library.UnadoptAsync(new OrganisationId(orgId), adoptionId, ct));

    // ---- the county's organisers -------------------------------------------------------------

    private static async Task<IResult> CountyAsync(ClaimsPrincipal user, CurriculumLibrary library, CancellationToken ct) =>
        Vetter(user) ?? Results.Ok(await library.ForCountyAsync(ct));

    private static async Task<IResult> CountyGetAsync(Guid curriculumId, ClaimsPrincipal user, CurriculumLibrary library, CancellationToken ct)
    {
        if (Vetter(user) is { } refused)
        {
            return refused;
        }

        CurriculumView? found = await library.GetAsync(null, curriculumId, ct);
        return found is null || (found.AuthorOrgId is not null && found.ReviewState == Modules.Workforce.Contracts.CurriculumReviewStates.Draft)
            ? ApiProblems.From(Error.NotFound("curriculum.no_curriculum", "There's no such curriculum."))
            : Results.Ok(found);
    }

    private static async Task<IResult> DecideAsync(Guid curriculumId, CurriculumDecisionRequest body, ClaimsPrincipal user, CurriculumLibrary library, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Vetter(user) ?? Done(await library.DecideAsync(curriculumId, body.Decision ?? "", body.Note, Actor(user), ct));
    }

    private static async Task<IResult> CountyArchiveAsync(Guid curriculumId, ClaimsPrincipal user, CurriculumLibrary library, CancellationToken ct) =>
        Vetter(user) ?? Done(await library.ArchiveAsync(null, curriculumId, Actor(user), ct));

    // ---- helpers -----------------------------------------------------------------------------

    private static Task<IResult?> AuthorAsync(ClaimsPrincipal user, IAuthorizationService authorization, Guid orgId) =>
        ScopeAsync(user, authorization, orgId, Permissions.Curriculum.Submit, OrganisationRoles.Admin, "curriculum.forbidden",
            "Your role in this organisation doesn't cover writing its curricula.");

    private static Task<IResult?> AdopterAsync(ClaimsPrincipal user, IAuthorizationService authorization, Guid orgId) =>
        ScopeAsync(user, authorization, orgId, Permissions.Curriculum.Adopt, OrganisationRoles.Staff, "curriculum.forbidden",
            "Your role in this organisation doesn't cover adopting curricula.");

    private static async Task<IResult?> ScopeAsync(ClaimsPrincipal user, IAuthorizationService authorization, Guid orgId, string permission, string role, string code, string detail) =>
        (await authorization.AuthorizeAsync(user, new AuthorizationTarget { OrganisationId = new OrganisationId(orgId) },
            new OrganisationScopeRequirement(permission, role))).Succeeded
            ? null
            : ApiProblems.From(Error.Forbidden(code, detail));

    private static IResult? Vetter(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Curriculum.Vet)
            ? null
            : ApiProblems.From(Error.Forbidden("curriculum.not_organiser", "The county's organisers vet curricula."));

    private static IResult Answer<T>(Result<T> result) => result.IsSuccess ? Results.Ok(result.Value) : ApiProblems.From(result.Error);

    private static IResult Done(Result result) => result.IsSuccess ? Results.NoContent() : ApiProblems.From(result.Error!);

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

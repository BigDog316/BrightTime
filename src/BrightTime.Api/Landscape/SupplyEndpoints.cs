using System.Security.Claims;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Landscape.Supply;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Landscape;

/// <summary>How many rows supply against need was worked out in.</summary>
public sealed record SupplyComputed(int Rows);

/// <summary>
/// Supply against need (M7, D141): the county's organisers load population figures by
/// neighbourhood under <c>/organiser/census</c>, and read programs and seats per 1,000 young
/// people under <c>/landscape/supply</c>, worked out nightly or when they ask.
/// </summary>
public static class SupplyEndpoints
{
    /// <summary>A neighbourhood-by-band CSV is small: 1 MB holds far more rows than a load takes.</summary>
    public const long MaxCensusBytes = 1024 * 1024;

    public static RouteGroupBuilder MapSupplyEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder supply = api.MapGroup("/landscape/supply").RequireAuthorization();
        supply.MapGet("", SupplyAsync).Produces<SupplyView>();
        supply.MapPost("/compute", ComputeAsync).Produces<SupplyComputed>();

        RouteGroupBuilder census = api.MapGroup("/organiser/census").RequireAuthorization();
        census.MapGet("", CensusAsync).Produces<IReadOnlyList<CensusVintage>>();
        census.MapPost("", LoadAsync).Accepts<string>("text/csv").Produces<CensusLoaded>();
        return api;
    }

    private static async Task<IResult> SupplyAsync(string? ageBand, Guid? category, ClaimsPrincipal user, ITenantContext tenant, SupplyAndNeed supply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (Viewer(user) is { } refused)
        {
            return refused;
        }

        Result<SupplyView> found = await supply.SupplyAsync(ageBand, category, tenant.Locale.Code, ct).ConfigureAwait(false);
        return found.IsSuccess ? Results.Ok(found.Value) : ApiProblems.From(found.Error);
    }

    private static async Task<IResult> ComputeAsync(ClaimsPrincipal user, SupplyAndNeed supply, CancellationToken ct) =>
        Viewer(user) ?? Results.Ok(new SupplyComputed(await supply.ComputeAsync(ct).ConfigureAwait(false)));

    private static async Task<IResult> CensusAsync(ClaimsPrincipal user, SupplyAndNeed supply, CancellationToken ct) =>
        Loader(user) ?? Results.Ok(await supply.CensusAsync(ct).ConfigureAwait(false));

    /// <summary>A CSV of populations in the body, for <c>?year=</c> from <c>?source=</c>.</summary>
    private static async Task<IResult> LoadAsync(int? year, string? source, HttpRequest request, ClaimsPrincipal user, SupplyAndNeed supply, CancellationToken ct)
    {
        if (Loader(user) is { } refused)
        {
            return refused;
        }

        if (request.ContentLength is > MaxCensusBytes)
        {
            return ApiProblems.From(Error.Validation("census.import_size", "Send up to 1 MB at a time."));
        }

        using StreamReader reader = new(request.Body, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        Result<CensusLoaded> loaded = await supply.LoadCensusAsync(await reader.ReadToEndAsync(ct).ConfigureAwait(false), year, source, Actor(user), ct).ConfigureAwait(false);
        return loaded.IsSuccess ? Results.Ok(loaded.Value) : ApiProblems.From(loaded.Error);
    }

    private static IResult? Viewer(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Dashboards.Ecosystem)
            ? null
            : ApiProblems.From(Error.Forbidden("supply.forbidden", "The county's organisers read supply against need."));

    private static IResult? Loader(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Census.Load)
            ? null
            : ApiProblems.From(Error.Forbidden("census.forbidden", "The county's organisers load population figures."));

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

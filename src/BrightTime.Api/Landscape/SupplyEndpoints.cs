using System.Security.Claims;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Landscape.Supply;
using BrightTime.Modules.Landscape.Transit;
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
        api.MapGet("/landscape/deserts", DesertsAsync).RequireAuthorization().Produces<DesertView>();

        RouteGroupBuilder census = api.MapGroup("/organiser/census").RequireAuthorization();
        census.MapGet("", CensusAsync).Produces<IReadOnlyList<CensusVintage>>();
        census.MapPost("", LoadAsync).Accepts<string>("text/csv").Produces<CensusLoaded>();

        // Transit (D142): timetables loaded by the county's organisers, travel times read with supply.
        supply.MapGet("/travel-time", TravelTimeAsync).Produces<IReadOnlyList<TravelRow>>();
        RouteGroupBuilder transit = api.MapGroup("/organiser/transit").RequireAuthorization();
        transit.MapGet("", FeedsAsync).Produces<IReadOnlyList<TransitFeedRow>>();
        transit.MapPost("", LoadFeedAsync).Accepts<byte[]>("application/zip").Produces<TransitFeedLoaded>();
        transit.MapDelete("/{feedId:guid}", RemoveFeedAsync).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    private static async Task<IResult> TravelTimeAsync(Guid? origin, string? mode, ClaimsPrincipal user, TransitFeeds transit, CancellationToken ct)
    {
        if (Viewer(user) is { } refused)
        {
            return refused;
        }

        if (origin is not { } hood)
        {
            return ApiProblems.From(Error.Validation("transit.origin", "Name the neighbourhood to travel from."));
        }

        Result<IReadOnlyList<TravelRow>> found = await transit.TravelFromAsync(hood, mode, ct).ConfigureAwait(false);
        return found.IsSuccess ? Results.Ok(found.Value) : ApiProblems.From(found.Error);
    }

    private static async Task<IResult> FeedsAsync(ClaimsPrincipal user, TransitFeeds transit, CancellationToken ct) =>
        TransitLoader(user) ?? Results.Ok(await transit.FeedsAsync(ct).ConfigureAwait(false));

    /// <summary>A GTFS zip in the body.</summary>
    private static async Task<IResult> LoadFeedAsync(HttpRequest request, ClaimsPrincipal user, TransitFeeds transit, CancellationToken ct)
    {
        if (TransitLoader(user) is { } refused)
        {
            return refused;
        }

        if (request.ContentLength is > TransitFeeds.MaxZipBytes)
        {
            return ApiProblems.From(Error.Validation("transit.too_big", "Upload a zip of up to 25 MB."));
        }

        using MemoryStream body = new();
        await request.Body.CopyToAsync(body, ct).ConfigureAwait(false);
        Result<TransitFeedLoaded> loaded = await transit.LoadAsync(body.ToArray(), Actor(user), ct).ConfigureAwait(false);
        return loaded.IsSuccess ? Results.Ok(loaded.Value) : ApiProblems.From(loaded.Error);
    }

    private static async Task<IResult> RemoveFeedAsync(Guid feedId, ClaimsPrincipal user, TransitFeeds transit, CancellationToken ct)
    {
        if (TransitLoader(user) is { } refused)
        {
            return refused;
        }

        Result removed = await transit.RemoveAsync(feedId, ct).ConfigureAwait(false);
        return removed.IsSuccess ? Results.NoContent() : ApiProblems.From(removed.Error!);
    }

    private static IResult? TransitLoader(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Transit.Load)
            ? null
            : ApiProblems.From(Error.Forbidden("transit.forbidden", "The county's organisers load transit timetables."));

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

    /// <summary>The desert scores for a band (D143), each with the drivers that make it up.</summary>
    private static async Task<IResult> DesertsAsync(string? ageBand, ClaimsPrincipal user, ITenantContext tenant, SupplyAndNeed supply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (Viewer(user) is { } refused)
        {
            return refused;
        }

        Result<DesertView> found = await supply.DesertsAsync(ageBand, tenant.Locale.Code, ct).ConfigureAwait(false);
        return found.IsSuccess ? Results.Ok(found.Value) : ApiProblems.From(found.Error);
    }

    private static async Task<IResult> ComputeAsync(ClaimsPrincipal user, SupplyAndNeed supply, CancellationToken ct) =>
        Refresher(user) ?? Results.Ok(new SupplyComputed(await supply.ComputeAsync(ct).ConfigureAwait(false)));

    /// <summary>Working it out now is the county's organisers' (D147); a civic viewer reads only.</summary>
    private static IResult? Refresher(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Analytics.Refresh)
            ? null
            : ApiProblems.From(Error.Forbidden("supply.forbidden", "The county's organisers work supply against need out on request."));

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

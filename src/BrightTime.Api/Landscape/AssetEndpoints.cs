using System.Security.Claims;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Landscape.Assets;
using BrightTime.Modules.Landscape.Contracts;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Landscape;

/// <summary>A feature an asset has, by its code and its name in the request's language.</summary>
public sealed record AssetFeatureResponse(string Code, string? Name);

/// <summary>
/// A verified asset (D137). Its photos' bytes are at the region's website, <c>/media/{mediaId}</c>;
/// <see cref="Neighbourhood"/> is the neighbourhood's code.
/// </summary>
public sealed record PublicAssetResponse(
    Guid Id,
    string Kind,
    string Name,
    string? Address,
    string? Locality,
    string? PostalCode,
    double Latitude,
    double Longitude,
    string? Neighbourhood,
    string? Phone,
    string? Website,
    IReadOnlyList<AssetFeatureResponse> Features,
    IReadOnlyList<Guid> Photos);

/// <summary>An organiser's note, rejecting an asset (D137).</summary>
public sealed record AssetNoteRequest(string? Note);

/// <summary>Merging an asset into another (D137): the one kept.</summary>
public sealed record AssetMergeRequest(Guid? Into);

/// <summary>The id of an asset just made.</summary>
public sealed record AssetCreated(Guid Id);

/// <summary>
/// The county's asset inventory (M7, D137). Anyone reads the verified assets
/// (<c>GET /public/assets</c>, plan/04's <c>assets.view_verified</c>). The county's organisers
/// (<c>assets.manage</c>) list, enter, change, import, verify, reject, close and merge them. Photos
/// are added and reviewed in the console.
/// </summary>
public static class AssetEndpoints
{
    public static RouteGroupBuilder MapAssetEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder county = api.MapGroup("/organiser/assets").RequireAuthorization();
        county.MapGet("/", ListAsync).Produces<IReadOnlyList<AssetRow>>();
        county.MapPost("/", CreateAsync).Produces<AssetCreated>(StatusCodes.Status201Created);
        county.MapPost("/import", ImportAsync).Accepts<string>("text/csv").Produces<ImportResult>();
        county.MapGet("/{assetId:guid}", GetAsync).Produces<AssetView>();
        county.MapPut("/{assetId:guid}", SaveAsync).Produces(StatusCodes.Status204NoContent);
        county.MapGet("/{assetId:guid}/duplicates", DuplicatesAsync).Produces<IReadOnlyList<DuplicateCandidate>>();
        county.MapPost("/{assetId:guid}/verify", VerifyAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{assetId:guid}/reject", RejectAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{assetId:guid}/close", CloseAsync).Produces(StatusCodes.Status204NoContent);
        county.MapPost("/{assetId:guid}/merge", MergeAsync).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    /// <summary>Verified assets, of a kind or in a neighbourhood (by its code) if asked, with their features named.</summary>
    public static async Task<IResult> PublicAsync(string? kind, string? neighbourhood, ITenantContext tenant, AssetInventory assets, IGeographyQueries geography,
        ITaxonomyQueries taxonomy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(geography);
        ArgumentNullException.ThrowIfNull(taxonomy);
        if (kind is { Length: > 0 } && !AssetKinds.All.Contains(kind, StringComparer.Ordinal))
        {
            return ApiProblems.From(Error.Validation("assets.kind", "There's no such kind of asset."));
        }

        IReadOnlyList<NeighbourhoodShape> hoods = await geography.GetNeighbourhoodsAsync(tenant.Locale.Code, ct).ConfigureAwait(false);
        Guid? hood = null;
        if (neighbourhood is { Length: > 0 })
        {
            hood = hoods.FirstOrDefault(h => string.Equals(h.Code, neighbourhood, StringComparison.OrdinalIgnoreCase))?.Id;
            if (hood is null)
            {
                return ApiProblems.From(Error.Validation("assets.neighbourhood", "There's no such neighbourhood."));
            }
        }

        IReadOnlyList<PublicAsset> found = await assets.PublicAsync(kind, hood, ct).ConfigureAwait(false);
        Dictionary<Guid, TermSummary> terms = (await taxonomy.GetTermsAsync([.. found.SelectMany(a => a.Features).Distinct()], tenant.Locale.Code, ct).ConfigureAwait(false))
            .ToDictionary(t => t.Id);
        return Results.Ok(found.Select(a => new PublicAssetResponse(a.Id, a.Kind, a.Name, a.Address, a.Locality, a.PostalCode, a.Latitude, a.Longitude,
            a.NeighbourhoodId is { } id ? hoods.FirstOrDefault(h => h.Id == id)?.Code : null, a.Phone, a.Website,
            [.. a.Features.Where(terms.ContainsKey).Select(t => new AssetFeatureResponse(terms[t].Code, terms[t].Name))], a.Photos)).ToList());
    }

    private static async Task<IResult> ListAsync(string? kind, string? status, Guid? neighbourhood, string? q, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct) =>
        Organiser(user) ?? Results.Ok(await assets.ListAsync(new AssetFilter(kind, status, neighbourhood, q), ct).ConfigureAwait(false));

    private static async Task<IResult> GetAsync(Guid assetId, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct)
    {
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        return await assets.GetAsync(assetId, ct).ConfigureAwait(false) is { } found
            ? Results.Ok(found)
            : ApiProblems.From(Error.NotFound("assets.not_found", "There's no such asset."));
    }

    private static async Task<IResult> CreateAsync(AssetInput body, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> made = await assets.SaveAsync(null, body, Actor(user), ct).ConfigureAwait(false);
        return made.IsSuccess ? Results.Created($"/api/v1/organiser/assets/{made.Value}", new AssetCreated(made.Value)) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> SaveAsync(Guid assetId, AssetInput body, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> saved = await assets.SaveAsync(assetId, body, Actor(user), ct).ConfigureAwait(false);
        return saved.IsSuccess ? Results.NoContent() : ApiProblems.From(saved.Error);
    }

    /// <summary>A CSV of open data in the body, as the console's import takes it.</summary>
    private static async Task<IResult> ImportAsync(HttpRequest request, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct)
    {
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        if (request.ContentLength is > 2 * 1024 * 1024)
        {
            return ApiProblems.From(Error.Validation("assets.import_size", "Send up to 2 MB at a time."));
        }

        using StreamReader reader = new(request.Body, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        Result<ImportResult> imported = await assets.ImportAsync(await reader.ReadToEndAsync(ct).ConfigureAwait(false), Actor(user), ct).ConfigureAwait(false);
        return imported.IsSuccess ? Results.Ok(imported.Value) : ApiProblems.From(imported.Error);
    }

    private static async Task<IResult> DuplicatesAsync(Guid assetId, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct) =>
        Organiser(user) ?? Results.Ok(await assets.DuplicatesAsync(assetId, ct).ConfigureAwait(false));

    private static async Task<IResult> VerifyAsync(Guid assetId, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct) =>
        Organiser(user) ?? Done(await assets.VerifyAsync(assetId, Actor(user), ct).ConfigureAwait(false));

    private static async Task<IResult> RejectAsync(Guid assetId, AssetNoteRequest body, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Organiser(user) ?? Done(await assets.RejectAsync(assetId, body.Note, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> CloseAsync(Guid assetId, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct) =>
        Organiser(user) ?? Done(await assets.CloseAsync(assetId, ct).ConfigureAwait(false));

    private static async Task<IResult> MergeAsync(Guid assetId, AssetMergeRequest body, ClaimsPrincipal user, AssetInventory assets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Organiser(user) is { } refused)
        {
            return refused;
        }

        return body.Into is { } into
            ? Done(await assets.MergeAsync(assetId, into, Actor(user), ct).ConfigureAwait(false))
            : ApiProblems.From(Error.Validation("assets.merge_self", "Say which asset to keep."));
    }

    private static IResult? Organiser(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Assets.Manage)
            ? null
            : ApiProblems.From(Error.Forbidden("assets.forbidden", "The county's organisers keep the asset inventory."));

    private static IResult Done(Result result) => result.IsSuccess ? Results.NoContent() : ApiProblems.From(result.Error!);

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

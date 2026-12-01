using System.Security.Claims;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Analytics.Dashboards;
using BrightTime.Modules.Analytics.Research;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Rollup;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.AspNetCore.Authorization;

namespace BrightTime.Api.Analytics;

/// <summary>The id of the export just asked for.</summary>
public sealed record ExportRequested(Guid Id);

/// <summary>A decision on an export: the data-use agreement's reference to approve, or the reason to refuse.</summary>
public sealed record ExportDecision(string? DuaReference, string? Note);

/// <summary>
/// The ecosystem dashboard (D144), for the county's organisers (<c>dashboard.ecosystem</c>): read
/// from the nightly rollup with small counts hidden, and rolled up again on request.
/// </summary>
public static class DashboardEndpoints
{
    public static RouteGroupBuilder MapDashboardEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        RouteGroupBuilder dashboard = api.MapGroup("/landscape/dashboard").RequireAuthorization();
        dashboard.MapGet("", ReadAsync).Produces<DashboardView>();
        dashboard.MapPost("/refresh", RefreshAsync).Produces<RollupResult>();

        // An organisation's own (D145): its staff and admins.
        api.MapGet("/org/{orgId:guid}/dashboard", OrganisationAsync).RequireAuthorization().Produces<DashboardView>();

        // Research exports (D146): asked for, decided by another organiser, downloaded by the one who asked.
        RouteGroupBuilder research = api.MapGroup("/research/exports").RequireAuthorization();
        research.MapGet("", MyExportsAsync).Produces<IReadOnlyList<ResearchExportView>>();
        research.MapPost("", RequestExportAsync).Produces<ExportRequested>(StatusCodes.Status201Created);
        research.MapGet("/{exportId:guid}/download", DownloadExportAsync).Produces(StatusCodes.Status200OK, contentType: "application/zip");
        RouteGroupBuilder approving = api.MapGroup("/organiser/research/exports").RequireAuthorization();
        approving.MapGet("", AllExportsAsync).Produces<IReadOnlyList<ResearchExportView>>();
        approving.MapPost("/{exportId:guid}/approve", ApproveExportAsync).Produces(StatusCodes.Status204NoContent);
        approving.MapPost("/{exportId:guid}/reject", RejectExportAsync).Produces(StatusCodes.Status204NoContent);
        approving.MapPost("/{exportId:guid}/revoke", RevokeExportAsync).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    private static async Task<IResult> MyExportsAsync(ClaimsPrincipal user, ResearchExports research, CancellationToken ct) =>
        Requester(user) ?? Results.Ok(await research.MineAsync(Actor(user), ct).ConfigureAwait(false));

    private static async Task<IResult> RequestExportAsync(ResearchRequest body, ClaimsPrincipal user, ResearchExports research, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Requester(user) is { } refused)
        {
            return refused;
        }

        Result<Guid> made = await research.RequestAsync(body, Actor(user), ct).ConfigureAwait(false);
        return made.IsSuccess ? Results.Created($"/api/v1/research/exports/{made.Value}", new ExportRequested(made.Value)) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> DownloadExportAsync(Guid exportId, HttpContext http, ClaimsPrincipal user, ResearchExports research, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (Requester(user) is { } refused)
        {
            return refused;
        }

        Result<ResearchFile> file = await research.DownloadAsync(exportId, Actor(user), ct).ConfigureAwait(false);
        if (!file.IsSuccess)
        {
            return ApiProblems.From(file.Error);
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.File(file.Value.Bytes, "application/zip", file.Value.FileName);
    }

    private static async Task<IResult> AllExportsAsync(ClaimsPrincipal user, ResearchExports research, CancellationToken ct) =>
        Approver(user) ?? Results.Ok(await research.AllAsync(Actor(user), ct).ConfigureAwait(false));

    private static async Task<IResult> ApproveExportAsync(Guid exportId, ExportDecision body, ClaimsPrincipal user, ResearchExports research, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Approver(user) ?? Done(await research.ApproveAsync(exportId, body.DuaReference, Actor(user), ct).ConfigureAwait(false));
    }

    private static async Task<IResult> RejectExportAsync(Guid exportId, ExportDecision body, ClaimsPrincipal user, ResearchExports research, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Approver(user) ?? Done(await research.RejectAsync(exportId, body.Note, Actor(user), ct).ConfigureAwait(false));
    }

    private static async Task<IResult> RevokeExportAsync(Guid exportId, ClaimsPrincipal user, ResearchExports research, CancellationToken ct) =>
        Approver(user) ?? Done(await research.RevokeAsync(exportId, ct).ConfigureAwait(false));

    private static IResult? Requester(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Research.Request)
            ? null
            : ApiProblems.From(Error.Forbidden("research.forbidden", "Researchers and the county's organisers ask for research exports."));

    private static IResult? Approver(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Research.Approve)
            ? null
            : ApiProblems.From(Error.Forbidden("research.forbidden", "The county's organisers decide research exports."));

    private static IResult Done(Result result) => result.IsSuccess ? Results.NoContent() : ApiProblems.From(result.Error!);

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));

    private static async Task<IResult> OrganisationAsync(
        Guid orgId, int? days, string? by, ClaimsPrincipal user, IAuthorizationService authorization, ITenantContext tenant, ProviderDashboard dashboard, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (!(await authorization.AuthorizeAsync(user, new AuthorizationTarget { OrganisationId = new OrganisationId(orgId) },
                new OrganisationScopeRequirement(Permissions.Dashboards.Provider, OrganisationRoles.Staff))).Succeeded)
        {
            return ApiProblems.From(Error.Forbidden("dashboard.forbidden", "Only this organisation's staff read its dashboard."));
        }

        Result<DashboardView> found = await dashboard.ReadAsync(orgId, days, by, tenant.Locale.Code, ct).ConfigureAwait(false);
        return found.IsSuccess ? Results.Ok(found.Value) : ApiProblems.From(found.Error);
    }

    /// <summary>The county's dashboard, or with <c>org</c> one organisation's as its staff see it (D147).</summary>
    private static async Task<IResult> ReadAsync(
        int? days, string? by, Guid? org, ClaimsPrincipal user, ITenantContext tenant, EcosystemDashboard dashboard, ProviderDashboard provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (Viewer(user) is { } refused)
        {
            return refused;
        }

        Result<DashboardView> found = org is { } one
            ? await provider.ReadAsync(one, days, by, tenant.Locale.Code, ct).ConfigureAwait(false)
            : await dashboard.ReadAsync(days, by, tenant.Locale.Code, ct).ConfigureAwait(false);
        return found.IsSuccess ? Results.Ok(found.Value) : ApiProblems.From(found.Error);
    }

    private static async Task<IResult> RefreshAsync(ClaimsPrincipal user, AnalyticsRollup rollup, CancellationToken ct) =>
        (user.HasPermission(Permissions.Analytics.Refresh)
            ? null
            : ApiProblems.From(Error.Forbidden("dashboard.forbidden", "The county's organisers work the dashboard out on request.")))
        ?? Results.Ok(await rollup.RunAsync(ct).ConfigureAwait(false));

    private static IResult? Viewer(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Dashboards.Ecosystem)
            ? null
            : ApiProblems.From(Error.Forbidden("dashboard.forbidden", "The county's organisers read the ecosystem dashboard."));
}

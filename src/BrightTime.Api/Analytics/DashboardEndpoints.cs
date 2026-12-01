using System.Security.Claims;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Analytics.Dashboards;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Rollup;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.AspNetCore.Authorization;

namespace BrightTime.Api.Analytics;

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
        return api;
    }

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

    private static async Task<IResult> ReadAsync(int? days, string? by, ClaimsPrincipal user, ITenantContext tenant, EcosystemDashboard dashboard, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (Viewer(user) is { } refused)
        {
            return refused;
        }

        Result<DashboardView> found = await dashboard.ReadAsync(days, by, tenant.Locale.Code, ct).ConfigureAwait(false);
        return found.IsSuccess ? Results.Ok(found.Value) : ApiProblems.From(found.Error);
    }

    private static async Task<IResult> RefreshAsync(ClaimsPrincipal user, AnalyticsRollup rollup, CancellationToken ct) =>
        Viewer(user) ?? Results.Ok(await rollup.RunAsync(ct).ConfigureAwait(false));

    private static IResult? Viewer(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.Dashboards.Ecosystem)
            ? null
            : ApiProblems.From(Error.Forbidden("dashboard.forbidden", "The county's organisers read the ecosystem dashboard."));
}

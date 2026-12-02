using System.Security.Claims;
using BrightTime.Hosting.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Integrations.Widgets;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Public;

/// <summary>What a partner's page may read about a widget: what it shows and where its frame lives.</summary>
public sealed record WidgetBootstrap(string Key, string Label, string Kind, WidgetPresets Presets, string? Accent, string? Locale, Uri EmbedUrl, Uri ScriptUrl);

/// <summary>
/// Widgets (D150). Organisers with <c>api_clients.manage</c> make and change them under
/// <c>/organiser/widgets</c>; anyone reads a live one's settings at <c>/public/widgets/{key}</c>,
/// which is what the website's <c>/embed/{key}</c> frame shows.
/// </summary>
public static class WidgetEndpoints
{
    public static RouteGroupBuilder MapWidgetEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.MapGet("/public/widgets/{key}", BootstrapAsync).AllowAnonymous().RequireRateLimiting(PublicEndpoints.RateLimit).RequireApiScope(ApiScope.Any)
            .Produces<WidgetBootstrap>();

        RouteGroupBuilder widgets = api.MapGroup("/organiser/widgets").RequireAuthorization();
        widgets.MapGet("", ListAsync).Produces<IReadOnlyList<WidgetView>>();
        widgets.MapPost("", CreateAsync).Produces<WidgetView>(StatusCodes.Status201Created);
        widgets.MapPut("/{widgetId:guid}", (Guid widgetId, WidgetInput body, ClaimsPrincipal user, WidgetConfigs store, CancellationToken ct) =>
            ChangeAsync(user, () => store.SaveAsync(widgetId, body, ct))).Produces(StatusCodes.Status204NoContent);
        widgets.MapPost("/{widgetId:guid}/disable", (Guid widgetId, ClaimsPrincipal user, WidgetConfigs store, CancellationToken ct) =>
            ChangeAsync(user, () => store.SetEnabledAsync(widgetId, false, ct))).Produces(StatusCodes.Status204NoContent);
        widgets.MapPost("/{widgetId:guid}/enable", (Guid widgetId, ClaimsPrincipal user, WidgetConfigs store, CancellationToken ct) =>
            ChangeAsync(user, () => store.SetEnabledAsync(widgetId, true, ct))).Produces(StatusCodes.Status204NoContent);
        return api;
    }

    private static async Task<IResult> BootstrapAsync(string key, WidgetConfigs store, SiteContext site, HttpContext http, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(http);
        if (await store.FindLiveAsync(key, ct).ConfigureAwait(false) is not { } w)
        {
            return ApiProblems.NotFound("There's no such widget, or it's switched off.");
        }

        Uri origin = site.BaseUrl ?? new Uri($"{http.Request.Scheme}://{http.Request.Host}/");
        Uri embed = new(origin, $"/embed/{w.Key}" + (w.Locale is { } l ? "?lang=" + Uri.EscapeDataString(l) : ""));
        return Results.Ok(new WidgetBootstrap(w.Key, w.Label, w.Kind, w.Presets, w.Accent, w.Locale, embed, new Uri(origin, "/embed.js")));
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, WidgetConfigs store, CancellationToken ct) =>
        Manager(user) ?? Results.Ok(await store.ListAsync(ct).ConfigureAwait(false));

    private static async Task<IResult> CreateAsync(WidgetInput body, ClaimsPrincipal user, WidgetConfigs store, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Manager(user) is { } refused)
        {
            return refused;
        }

        Result<WidgetView> made = await store.CreateAsync(body, new UserId(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user.")), ct)
            .ConfigureAwait(false);
        return made.IsSuccess ? Results.Created($"/api/v1/organiser/widgets/{made.Value.Id}", made.Value) : ApiProblems.From(made.Error);
    }

    private static async Task<IResult> ChangeAsync(ClaimsPrincipal user, Func<Task<Result>> change)
    {
        if (Manager(user) is { } refused)
        {
            return refused;
        }

        Result changed = await change().ConfigureAwait(false);
        return changed.IsSuccess ? Results.NoContent() : ApiProblems.From(changed.Error);
    }

    private static IResult? Manager(ClaimsPrincipal user) =>
        user.HasPermission(Permissions.ApiClients.Manage)
            ? null
            : ApiProblems.From(Error.Forbidden("widget.forbidden", "The county's organisers look after widgets."));
}

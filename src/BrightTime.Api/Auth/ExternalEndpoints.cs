using System.Security.Claims;
using BrightTime.Hosting.Auditing;
using BrightTime.Hosting.Auth;
using BrightTime.Hosting.Tenancy;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;

namespace BrightTime.Api.Auth;

/// <summary>An external provider the app may offer: its key, for the web's start route, and its name.</summary>
public sealed record ExternalProviderResponse(string Key, string Name);

public sealed record ExternalTokenRequest(string? Code, string? Verifier, string? DeviceId);

/// <summary>The app's code for an identity to connect, and its PKCE verifier (D162).</summary>
public sealed record ExternalConnectRequest(string? Code, string? Verifier);

/// <summary>
/// A provider and whether this account is connected to it (D162). <c>Offered</c> is false for a
/// school's provider the county has switched off: a connection to it can still be removed.
/// </summary>
public sealed record ExternalLoginResponse(string Key, string Name, bool Offered, DateTimeOffset? ConnectedAt);

/// <summary>
/// External sign-in from the app (D41; docs/plan/05's <c>/auth/external</c>). The provider flow runs
/// on the web, in the system browser, which hands the app a one-time code; here the app trades the
/// code and its PKCE verifier for tokens, as <see cref="TokenEndpoints"/> does a password.
/// </summary>
/// <remarks>
/// The providers are the web's (<c>Auth:External</c>), so a deployment gives both hosts the same
/// section. As on the web (D17), only an account already connected to the provider signs in;
/// nothing is created or matched by email. Rate limited with the sign-in routes.
/// <para>
/// A school's provider (<c>School</c>, D162) is listed and connected only while the county's
/// school sign-in is on. The app connects a provider by running its flow on the web, which hands
/// back a code for the identity; <c>POST /auth/external/connect</c> redeems it with the verifier
/// and connects it to the signed-in account, after a recent sign-in, as adding a passkey needs.
/// </para>
/// </remarks>
public static class ExternalEndpoints
{
    public static RouteGroupBuilder MapExternalEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder external = api.MapGroup("/auth/external").RequireRateLimiting(ApiComposition.SignInLimit);
        external.MapGet("/providers", ProvidersAsync).AllowAnonymous();
        external.MapPost("/token", TokenAsync).AllowAnonymous();
        external.MapPost("/connect", ConnectAsync).RequireAuthorization(PasskeyEndpoints.ManagePolicy);

        RouteGroupBuilder mine = api.MapGroup("/me/external-logins").RequireAuthorization();
        mine.MapGet("/", ListAsync);
        mine.MapDelete("/{provider}", DisconnectAsync).RequireAuthorization(PasskeyEndpoints.ManagePolicy);
        return api;
    }

    private sealed record Provider(string Key, string Name, bool School);

    private static IReadOnlyList<Provider> Configured(IConfiguration configuration) =>
        [.. configuration.GetSection("Auth:External").GetChildren()
            .Select(p => new Provider(p.Key, p["DisplayName"] is { Length: > 0 } name ? name : p.Key, p.GetValue<bool>("School")))
            .OrderBy(p => p.Name, StringComparer.CurrentCulture)];

    /// <summary>The configured providers, without a school's while the county has school sign-in off.</summary>
    private static async Task<IReadOnlyList<Provider>> OfferedAsync(IConfiguration configuration, IFeatureFlags flags, CancellationToken ct)
    {
        IReadOnlyList<Provider> all = Configured(configuration);
        bool schoolOn = all.Any(p => p.School) && await flags.IsEnabledAsync(FeatureFlagKeys.SchoolSignIn, ct);
        return [.. all.Where(p => !p.School || schoolOn)];
    }

    private static async Task<IResult> ProvidersAsync(IConfiguration configuration, IFeatureFlags flags, CancellationToken ct) =>
        Results.Ok((await OfferedAsync(configuration, flags, ct)).Select(p => new ExternalProviderResponse(p.Key, p.Name)).ToList());

    private static async Task<IResult> ConnectAsync(
        ExternalConnectRequest body,
        ClaimsPrincipal principal,
        ExternalLinkCodes codes,
        ExternalLogins logins,
        IConfiguration configuration,
        IFeatureFlags flags,
        TenantContext tenant,
        AuditTrail audit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        UserId me = Actor(principal);
        ExternalIdentity? identity = await codes.RedeemAsync(tenant.TenantId, body.Code, body.Verifier, ct);
        if (identity is null)
        {
            audit.Record(AuthAudit.Refused(AuthAudit.ExternalConnected, me, "external_code_rejected"));
            return ApiProblems.From(Error.Validation("external.code_rejected", "That code has expired or was already used. Start again."));
        }

        if (!(await OfferedAsync(configuration, flags, ct)).Any(p => p.Key == identity.Provider))
        {
            audit.Record(AuthAudit.Refused(AuthAudit.ExternalConnected, me, "external_provider_off"));
            return ApiProblems.From(Error.Conflict("external.unavailable", $"Connecting {identity.DisplayName} isn't switched on here.",
                new Dictionary<string, object> { ["provider"] = identity.DisplayName }));
        }

        Result linked = await logins.LinkAsync(tenant.TenantId, me, identity.Issuer, identity.Subject, identity.DisplayName, ct);
        if (!linked.IsSuccess)
        {
            audit.Record(AuthAudit.Refused(AuthAudit.ExternalConnected, me, linked.Error!.Code));
            return ApiProblems.From(linked.Error);
        }

        audit.Record(AuthAudit.Allowed(AuthAudit.ExternalConnected, me, detail: new Dictionary<string, string>
        {
            ["provider"] = identity.Provider,
            ["channel"] = "app",
        }));
        return Results.NoContent();
    }

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal principal, ExternalLogins logins, IConfiguration configuration, IFeatureFlags flags, TenantContext tenant, CancellationToken ct)
    {
        IReadOnlyList<ExternalLoginSummary> connected = await logins.ListAsync(tenant.TenantId, Actor(principal), ct);
        HashSet<string> offered = [.. (await OfferedAsync(configuration, flags, ct)).Select(p => p.Key)];

        // As the web's Sign-in and security page: what's offered, and anything connected that isn't any more.
        return Results.Ok(Configured(configuration)
            .Select(p => new ExternalLoginResponse(p.Key, p.Name, offered.Contains(p.Key), connected.FirstOrDefault(c => c.DisplayName == p.Name)?.LinkedAt))
            .Where(p => p.Offered || p.ConnectedAt is not null)
            .ToList());
    }

    private static async Task<IResult> DisconnectAsync(
        string provider, ClaimsPrincipal principal, ExternalLogins logins, IConfiguration configuration, TenantContext tenant, AuditTrail audit, CancellationToken ct)
    {
        UserId me = Actor(principal);
        Provider? configured = Configured(configuration).FirstOrDefault(p => p.Key == provider);
        ExternalLoginSummary? connected = configured is null ? null
            : (await logins.ListAsync(tenant.TenantId, me, ct)).FirstOrDefault(c => c.DisplayName == configured.Name);
        if (connected is null || !await logins.UnlinkAsync(tenant.TenantId, me, connected.Issuer, ct))
        {
            return ApiProblems.NotFound("Your account isn't connected to that provider.");
        }

        audit.Record(AuthAudit.Allowed(AuthAudit.ExternalDisconnected, me, detail: new Dictionary<string, string>
        {
            ["issuer"] = connected.Issuer,
            ["channel"] = "app",
        }));
        return Results.NoContent();
    }

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));

    private static async Task<IResult> TokenAsync(
        ExternalTokenRequest body,
        AppSignInCodes codes,
        BrightTimePrincipalFactory principals,
        TokenSessions sessions,
        AccessTokens tokens,
        TokenOptions options,
        TenantContext tenant,
        SiteContext site,
        AuditTrail audit,
        IClock clock,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        DateTimeOffset now = clock.UtcNow;
        (UserId User, string Method)? redeemed = await codes.RedeemAsync(tenant.TenantId, body.Code, body.Verifier, ct);
        ClaimsPrincipal? principal = redeemed is { } r
            ? await principals.CreateAsync(tenant.TenantId, r.User, new AuthenticationEvent(r.Method, now), ct)
            : null;
        if (principal is null)
        {
            audit.Record(AuthAudit.Refused(AuthAudit.SignIn, redeemed?.User, "app_code_rejected", AuthenticationMethods.External) with
            { Detail = TokenEndpoints.Channel(AuthenticationMethods.External) });
            return TokenEndpoints.InvalidGrant();
        }

        (UserId user, string method) = redeemed!.Value;
        IssuedRefreshToken refresh = await sessions.IssueAsync(
            tenant.TenantId, user, method, body.DeviceId, options.LifetimeFor(principal.FindFirstValue(BrightTimeClaims.AccountKind) ?? "adult"), ct);
        audit.Record(AuthAudit.Allowed(AuthAudit.SignIn, user, method, TokenEndpoints.Channel(method)));
        return TokenEndpoints.Issued(tokens, principal, site, refresh, now, options);
    }
}

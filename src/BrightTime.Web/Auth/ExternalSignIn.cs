using System.Security.Claims;
using System.Text.RegularExpressions;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace BrightTime.Web.Auth;

/// <summary>
/// Sign-in with external OpenID Connect providers (decision D17).
/// </summary>
/// <remarks>
/// <para>
/// Each provider is an authorization-code flow with PKCE. ASP.NET Core's handler checks the
/// state, the nonce and the ID token's signature, issuer, audience and lifetime, then signs in
/// to a short-lived "external" cookie. <see cref="FinishPath"/> reads that cookie once, throws
/// it away, and does exactly one of two things:
/// </para>
/// <list type="bullet">
/// <item>signs in the account already connected to that issuer and subject; or</item>
/// <item>when the flow was started from Sign-in and security, connects the external account
/// to the person who started it, if they are still the one signed in.</item>
/// </list>
/// <para>
/// It never creates an account and never matches on email.
/// </para>
/// <para>
/// A school's provider (D162) is offered and honoured only while the county's school sign-in is
/// on (<see cref="ExternalProviders"/>), at every step. Its portal may start the sign-in
/// (<see cref="LaunchPath"/>), and the app may connect one (<see cref="AppConnectPath"/>): the web
/// hands the app a code for the identity, which the signed-in app redeems through the API.
/// </para>
/// </remarks>
public static partial class ExternalSignIn
{
    public const string ExternalScheme = "BrightTime.External";
    public const string StartPath = "/sign-in/external";
    public const string LinkPath = "/account/external/link";
    public const string FinishPath = "/sign-in/external/done";

    /// <summary>The app's start (D41): a GET the system browser opens, with the app's PKCE challenge and state.</summary>
    public const string AppStartPath = "/sign-in/external/app/{provider}";

    /// <summary>The app connecting a provider to the account it's signed in to (D162): as <see cref="AppStartPath"/>, but the code carries the identity.</summary>
    public const string AppConnectPath = "/sign-in/external/app/{provider}/connect";

    /// <summary>
    /// Where a school portal starts a sign-in (D162; OpenID Connect Core's third-party initiated
    /// login): a GET naming the provider's issuer, for a school's provider only.
    /// </summary>
    public const string LaunchPath = "/sign-in/external/{provider}/launch";

    private const string ProviderItem = "brighttime.provider";
    private const string AppChallengeItem = "brighttime.app.challenge";
    private const string AppStateItem = "brighttime.app.state";
    private const string LinkItem = "brighttime.link";
    private const string ConnectItem = "brighttime.app.connect";
    private const string ReturnItem = "brighttime.return";

    public static string SchemeFor(string provider) => "oidc-" + provider;

    /// <summary>The portal's start for a school's provider, with its issuer, as the portal would send it.</summary>
    public static string LaunchFor(string provider, ExternalProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return LaunchPath.Replace("{provider}", provider, StringComparison.Ordinal)
            + "?iss=" + Uri.EscapeDataString(options.Authority?.AbsoluteUri.TrimEnd('/') ?? string.Empty);
    }

    public static void AddProviders(AuthenticationBuilder builder, AuthOptions auth, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(auth);

        CookieSecurePolicy secure = environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

        builder.AddCookie(ExternalScheme, o =>
        {
            o.Cookie.Name = "brighttime.external";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.Cookie.SecurePolicy = secure;
            o.ExpireTimeSpan = TimeSpan.FromMinutes(5);
            o.SlidingExpiration = false;
        });

        foreach ((string key, ExternalProviderOptions provider) in auth.External)
        {
            if (!ProviderKey().IsMatch(key) || provider.Authority is null || string.IsNullOrWhiteSpace(provider.ClientId))
            {
                throw new InvalidOperationException(
                    $"Auth:External:{key} needs a name of a-z, 0-9 and hyphens, an Authority and a ClientId.");
            }

            builder.AddOpenIdConnect(SchemeFor(key), provider.DisplayName, o =>
            {
                o.SignInScheme = ExternalScheme;
                o.Authority = provider.Authority.AbsoluteUri;
                o.ClientId = provider.ClientId;
                o.ClientSecret = provider.ClientSecret;
                o.ResponseType = OpenIdConnectResponseType.Code;

                // Query, not form_post: the provider's redirect is then a top-level GET, so the
                // correlation and nonce cookies can stay SameSite=Lax rather than None.
                o.ResponseMode = OpenIdConnectResponseMode.Query;
                o.UsePkce = true;
                o.CallbackPath = "/signin-oidc-" + key;
                o.Scope.Clear();
                o.Scope.Add(OpenIdConnectScope.OpenId);
                o.MapInboundClaims = false;
                o.SaveTokens = false;
                o.GetClaimsFromUserInfoEndpoint = false;
                o.CorrelationCookie.SameSite = SameSiteMode.Lax;
                o.CorrelationCookie.SecurePolicy = secure;
                o.NonceCookie.SameSite = SameSiteMode.Lax;
                o.NonceCookie.SecurePolicy = secure;
                o.Events.OnRemoteFailure = context =>
                {
                    context.Response.Redirect("/sign-in?external=failed");
                    context.HandleResponse();
                    return Task.CompletedTask;
                };
                o.Events.OnAccessDenied = context =>
                {
                    context.Response.Redirect("/sign-in?external=cancelled");
                    context.HandleResponse();
                    return Task.CompletedTask;
                };

                // A school portal may send the person straight here with a code and no state
                // (D162). Nothing this site started, so the code is never used: the sign-in starts
                // again properly, and the provider, already signed in, sends them straight back.
                if (provider.School)
                {
                    string relaunch = LaunchFor(key, provider);
                    o.Events.OnMessageReceived = context =>
                    {
                        // The request's own state: the handler has already moved the message's into Properties.
                        if (string.IsNullOrEmpty(context.Request.Query["state"]) && !string.IsNullOrEmpty(context.Request.Query["code"]))
                        {
                            context.Response.Redirect(relaunch);
                            context.HandleResponse();
                        }

                        return Task.CompletedTask;
                    };
                }
            });
        }
    }

    public static IEndpointRouteBuilder MapExternalSignIn(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // Start: a form post with antiforgery, so another site cannot start a flow for you.
        endpoints.MapPost(StartPath, async (HttpContext http, IAntiforgery antiforgery, ExternalProviders providers) =>
        {
            IFormCollection? form = await ValidFormAsync(http, antiforgery).ConfigureAwait(false);
            string provider = form?["provider"].ToString() ?? string.Empty;
            if (form is null || await providers.OfferedAsync(provider, http.RequestAborted).ConfigureAwait(false) is null)
            {
                return Results.BadRequest();
            }

            return Challenge(provider, link: null, returnUrl: form["returnUrl"]);
        });

        // From the app (D41): a GET, because the system browser opens it. Starting one for someone
        // else gets nothing: the code goes to the device that finishes it, bound to a challenge
        // whose verifier only the starting app holds.
        endpoints.MapGet(AppStartPath, async (string provider, string? challenge, string? state, ExternalProviders providers, HttpContext http) =>
            !AppSignInCodes.IsChallenge(challenge) || !AppState().IsMatch(state ?? string.Empty)
            || await providers.OfferedAsync(provider, http.RequestAborted).ConfigureAwait(false) is null
                ? Results.BadRequest()
                : Challenge(provider, link: null, returnUrl: null, app: (challenge!, state!)));

        // The app connecting a provider (D162). Same shape: what comes back is a code for the
        // identity, which only the starting app can redeem, and only while signed in.
        endpoints.MapGet(AppConnectPath, async (string provider, string? challenge, string? state, ExternalProviders providers, HttpContext http) =>
            !AppSignInCodes.IsChallenge(challenge) || !AppState().IsMatch(state ?? string.Empty)
            || await providers.OfferedAsync(provider, http.RequestAborted).ConfigureAwait(false) is null
                ? Results.BadRequest()
                : Challenge(provider, link: null, returnUrl: null, app: (challenge!, state!), connect: true));

        // A school portal's start (D162). A GET another site sends people to, unlike the sign-in
        // page's: the worst it can do is sign someone in to their own connected account.
        endpoints.MapGet(LaunchPath, async (string provider, string? iss, ExternalProviders providers, HttpContext http) =>
            await providers.OfferedAsync(provider, http.RequestAborted).ConfigureAwait(false) is { School: true, Authority: { } authority }
            && string.Equals(iss?.TrimEnd('/'), authority.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal)
                ? Challenge(provider, link: null, returnUrl: null)
                : Results.BadRequest());

        endpoints.MapPost(LinkPath, async (HttpContext http, IAntiforgery antiforgery, ExternalProviders providers) =>
        {
            IFormCollection? form = await ValidFormAsync(http, antiforgery).ConfigureAwait(false);
            string provider = form?["provider"].ToString() ?? string.Empty;
            if (form is null || http.User.GetUserId() is not { } user
                || await providers.OfferedAsync(provider, http.RequestAborted).ConfigureAwait(false) is null)
            {
                return Results.BadRequest();
            }

            return Challenge(provider, link: user, returnUrl: null);
        }).RequireAuthorization(StepUp.Policy);

        endpoints.MapGet(FinishPath, async (
            HttpContext http,
            ITenantContext tenant,
            IOptions<AuthOptions> options,
            ExternalProviders providers,
            ExternalLogins logins,
            AppSignInCodes codes,
            ExternalLinkCodes linkCodes,
            BrightTimePrincipalFactory factory,
            IClock clock,
            AuditTrail audit) =>
        {
            AuthenticateResult external = await http.AuthenticateAsync(ExternalScheme).ConfigureAwait(false);
            await http.SignOutAsync(ExternalScheme).ConfigureAwait(false);
            (string Challenge, string State)? app =
                external.Properties?.Items.TryGetValue(AppChallengeItem, out string? challenge) == true && challenge is not null
                && external.Properties.Items.TryGetValue(AppStateItem, out string? appState) && appState is not null
                    ? (challenge, appState)
                    : null;

            if (!external.Succeeded
                || external.Properties?.Items.TryGetValue(ProviderItem, out string? provider) != true
                || provider is null
                || !options.Value.External.TryGetValue(provider, out ExternalProviderOptions? settings)
                || external.Principal.FindFirst("sub") is not { Value.Length: > 0 } sub)
            {
                audit.Record(AuthAudit.Refused(AuthAudit.SignIn, null, "external_flow_failed", AuthenticationMethods.External));
                return app is { } failed ? ToApp(options.Value, failed.State, ("error", "failed")) : Results.LocalRedirect("/sign-in?external=failed");
            }

            // The issuer the handler validated the token against, not anything the token body says.
            string issuer = sub.Issuer;
            IDictionary<string, string?> items = external.Properties.Items;
            bool linking = items.TryGetValue(LinkItem, out string? linkFor) && linkFor is not null;

            // A school's provider switched off since the flow began (D162): nothing it says counts.
            if (await providers.OfferedAsync(provider, http.RequestAborted).ConfigureAwait(false) is null)
            {
                audit.Record(AuthAudit.Refused(AuthAudit.SignIn, null, "external_provider_off", AuthenticationMethods.External));
                return app is { } off ? ToApp(options.Value, off.State, ("error", "unavailable"), ("provider", provider))
                    : linking ? Results.LocalRedirect("/account/security?external=unavailable")
                    : Results.LocalRedirect("/sign-in?external=unavailable&provider=" + Uri.EscapeDataString(provider));
            }

            // The app connecting (D162): the identity goes to the app as a code, bound to its
            // challenge. The app, signed in, connects it through the API.
            if (app is { } connecting && items.ContainsKey(ConnectItem))
            {
                string identityCode = await linkCodes.IssueAsync(
                    tenant.TenantId, new ExternalIdentity(issuer, sub.Value, settings.DisplayName, provider), connecting.Challenge, http.RequestAborted).ConfigureAwait(false);
                return ToApp(options.Value, connecting.State, ("code", identityCode));
            }

            if (linking)
            {
                // Connect only for the person who started it, and only while they are still signed in.
                if (http.User.GetUserId() is not { } current || current.ToString("N") != linkFor)
                {
                    return Results.LocalRedirect("/account/security?external=wrong_session");
                }

                Result linked = await logins.LinkAsync(tenant.TenantId, new UserId(current), issuer, sub.Value, settings.DisplayName, http.RequestAborted).ConfigureAwait(false);
                audit.Record(linked.IsSuccess
                    ? AuthAudit.Allowed(AuthAudit.ExternalConnected, new UserId(current), detail: new Dictionary<string, string> { ["provider"] = provider })
                    : AuthAudit.Refused(AuthAudit.ExternalConnected, new UserId(current), linked.Error!.Code));
                return Results.LocalRedirect(linked.IsSuccess
                    ? "/account/security?external=connected"
                    : "/account/security?external=" + (linked.Error!.Code == "external.in_use" ? "in_use" : "already"));
            }

            UserId? user = await logins.FindAsync(tenant.TenantId, issuer, sub.Value, http.RequestAborted).ConfigureAwait(false);

            // From the app: no cookie here. A one-time code, bound to the app's challenge, goes to
            // the app, and the API turns it into tokens (D41). An unconnected account gets nothing.
            if (app is { } fromApp)
            {
                if (user is not { } appUser || await factory.CreateAsync(tenant.TenantId, appUser, new AuthenticationEvent(AuthenticationMethods.External, clock.UtcNow), http.RequestAborted).ConfigureAwait(false) is null)
                {
                    audit.Record(AuthAudit.Refused(AuthAudit.SignIn, user, "external_account_not_connected", AuthenticationMethods.External));
                    return ToApp(options.Value, fromApp.State, ("error", "unconnected"), ("provider", provider));
                }

                string code = await codes.IssueAsync(tenant.TenantId, appUser, AuthenticationMethods.External, fromApp.Challenge, http.RequestAborted).ConfigureAwait(false);
                return ToApp(options.Value, fromApp.State, ("code", code));
            }

            ClaimsPrincipal? principal = user is { } id
                ? await factory.CreateAsync(tenant.TenantId, id, new AuthenticationEvent(AuthenticationMethods.External, clock.UtcNow), http.RequestAborted).ConfigureAwait(false)
                : null;
            if (principal is null)
            {
                audit.Record(AuthAudit.Refused(AuthAudit.SignIn, user, "external_account_not_connected", AuthenticationMethods.External));
                return Results.LocalRedirect("/sign-in?external=unconnected&provider=" + Uri.EscapeDataString(provider));
            }

            audit.Record(AuthAudit.Allowed(AuthAudit.SignIn, user, AuthenticationMethods.External, new Dictionary<string, string> { ["provider"] = provider }));
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal).ConfigureAwait(false);
            items.TryGetValue(ReturnItem, out string? returnUrl);
            return Results.LocalRedirect(ConsoleServices.LocalReturnPath(returnUrl, principal));
        });

        return endpoints;
    }

    private static IResult Challenge(string provider, Guid? link, string? returnUrl, (string Challenge, string State)? app = null, bool connect = false)
    {
        var properties = new AuthenticationProperties { RedirectUri = FinishPath };
        properties.Items[ProviderItem] = provider;
        if (app is { } fromApp)
        {
            properties.Items[AppChallengeItem] = fromApp.Challenge;
            properties.Items[AppStateItem] = fromApp.State;
            if (connect)
            {
                properties.Items[ConnectItem] = "1";
            }
        }

        if (link is { } user)
        {
            properties.Items[LinkItem] = user.ToString("N");
        }

        if (!string.IsNullOrEmpty(returnUrl))
        {
            properties.Items[ReturnItem] = returnUrl;
        }

        return Results.Challenge(properties, [SchemeFor(provider)]);
    }

    /// <summary>
    /// Back to the app's scheme, everything in the fragment, which no server log sees. Not a local
    /// redirect, by design: the configured callback is the one place this site sends anyone away.
    /// </summary>
    private static IResult ToApp(AuthOptions options, string state, params (string Name, string Value)[] values) =>
        Results.Redirect(options.AppCallback.GetLeftPart(UriPartial.Path) + "#"
            + string.Join('&', values.Append((Name: "state", Value: state)).Select(v => v.Name + "=" + Uri.EscapeDataString(v.Value))));

    private static async Task<IFormCollection?> ValidFormAsync(HttpContext http, IAntiforgery antiforgery)
    {
        if (!http.Request.HasFormContentType)
        {
            return null;
        }

        try
        {
            await antiforgery.ValidateRequestAsync(http).ConfigureAwait(false);
        }
        catch (AntiforgeryValidationException)
        {
            return null;
        }

        return await http.Request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex ProviderKey();

    /// <summary>The app's state: opaque to this site, base64url, long enough to be unguessable.</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]{16,128}$")]
    private static partial Regex AppState();
}

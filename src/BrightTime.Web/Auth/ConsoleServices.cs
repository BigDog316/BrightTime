using System.Security.Claims;
using System.Threading.RateLimiting;
using BrightTime.Abstractions.Messaging;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Messaging;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Provider;
using BrightTime.Modules.Directory.Review;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.Consent;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Opportunities.Editing;
using BrightTime.Modules.Opportunities.Import;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using BrightTime.Web.Composition;
using BrightTime.Web.Tenancy;
using Fido2NetLib;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace BrightTime.Web.Auth;

/// <summary>Authentication, authorisation and the services behind the provider and organiser consoles.</summary>
public static class ConsoleServices
{
    public const string ReviewPolicy = "console.review";
    public const string VetPolicy = "console.vet";
    public const string AuditPolicy = "console.audit";
    public const string WordingPolicy = "console.wording";

    public const string TaxonomyPolicy = "console.taxonomy";

    public const string CollectionsPolicy = "console.collections";

    public const string NeighbourhoodPagesPolicy = "console.neighbourhood_pages";

    /// <summary>The county's clearance rules (D99): a tenant setting.</summary>
    public const string ClearanceRulesPolicy = "console.clearance_rules";

    /// <summary>The county's moderation queue (D114): held messages, for network organisers and moderators.</summary>
    public const string ModerationPolicy = "console.moderation";

    /// <summary>The county's training courses and what it requires of whom (D130), for network organisers.</summary>
    public const string TrainingPolicy = "console.training";

    /// <summary>The county's curriculum vetting and its own curricula (D134), for network organisers.</summary>
    public const string CurriculumPolicy = "console.curriculum";

    /// <summary>The county's asset inventory and its photo review (D137), for network organisers.</summary>
    public const string AssetsPolicy = "console.assets";

    /// <summary>The county's field campaigns and the review of what collectors record (D138), for network organisers.</summary>
    public const string FieldPolicy = "console.field";
    public const string SurveysPolicy = "console.surveys";
    public const string SurveyResultsPolicy = "console.survey_results";
    public const string SupplyPolicy = "console.supply";
    public const string CensusPolicy = "console.census";
    public const string TransitPolicy = "console.transit";
    public const string ResearchPolicy = "console.research";
    public const string ResearchApprovalPolicy = "console.research_approval";
    public const string ApiClientsPolicy = "console.api_clients";

    /// <summary>District connections and their agreements (D158): the county's network organisers and platform admins.</summary>
    public const string DistrictsPolicy = "console.districts";

    /// <summary>Requests about people's data (D163): the county's network organisers and platform admins.</summary>
    public const string SubjectRequestsPolicy = "console.subject_requests";

    /// <summary>The register of security incidents (D165): the county's network organisers and platform admins.</summary>
    public const string IncidentsPolicy = "console.incidents";

    /// <summary>Barriers reported from the accessibility statement (D169): the county's network organisers and platform admins.</summary>
    public const string AccessibilityPolicy = "console.accessibility";

    private const string AuthDataSourceKey = "auth";

    /// <summary>How long a cookie's claims are trusted before they are rebuilt from the database.</summary>
    public static readonly TimeSpan RevalidateAfter = TimeSpan.FromMinutes(5);

    public static IServiceCollection AddBrightTimeConsoles(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        AuthOptions auth = configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new();
        FinderOptions finder = configuration.GetSection(FinderOptions.SectionName).Get<FinderOptions>() ?? new();

        TenancyOptions tenancy = configuration.GetSection(TenancyOptions.SectionName).Get<TenancyOptions>() ?? new();
        bool hasDatabase = finder.Mode == FinderMode.Sql;
        bool canSignIn = hasDatabase && !string.IsNullOrWhiteSpace(auth.ConnectionString);
        bool devSignIn = canSignIn && auth.DevelopmentSignIn && environment.IsDevelopment();
        services.AddSingleton(new ConsoleAvailability(hasDatabase, canSignIn, devSignIn));

        AuthenticationBuilder authentication = services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme);
        services.AddScoped<ExternalProviders>();
        authentication
            .AddCookie(options =>
            {
                options.Cookie.Name = "brighttime.session";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = environment.IsDevelopment()
                    ? CookieSecurePolicy.SameAsRequest
                    : CookieSecurePolicy.Always;
                options.LoginPath = "/sign-in";
                options.LogoutPath = "/sign-out";
                options.AccessDeniedPath = "/access-denied";
                options.ReturnUrlParameter = "returnUrl";
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = true;
                options.Events.OnValidatePrincipal = RevalidateAsync;
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(ReviewPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Listings.Review)))
            .AddPolicy(VetPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Organisations.Vet)))
            .AddPolicy(TaxonomyPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Taxonomy.Manage)))
            .AddPolicy(CollectionsPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Collections.Manage)))
            .AddPolicy(NeighbourhoodPagesPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.NeighbourhoodPages.Manage)))
            .AddPolicy(WordingPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Tenant.Settings)))
            .AddPolicy(ClearanceRulesPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Tenant.Settings)))
            .AddPolicy(ModerationPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Moderation.Triage)))
            .AddPolicy(TrainingPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Courses.Author)))
            .AddPolicy(CurriculumPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Curriculum.Vet)))
            .AddPolicy(AssetsPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Assets.Manage)))
            .AddPolicy(FieldPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Field.Review)))
            .AddPolicy(SurveysPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Surveys.Author)))
            .AddPolicy(SurveyResultsPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Surveys.ViewResponses)))
            .AddPolicy(SupplyPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Dashboards.Ecosystem)))
            .AddPolicy(CensusPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Census.Load)))
            .AddPolicy(TransitPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Transit.Load)))
            .AddPolicy(ResearchPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Research.Request)))
            .AddPolicy(ResearchApprovalPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Research.Approve)))
            .AddPolicy(ApiClientsPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.ApiClients.Manage)))
            .AddPolicy(DistrictsPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Districts.Configure)))
            .AddPolicy(SubjectRequestsPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.SubjectRequests.Fulfil)))
            .AddPolicy(IncidentsPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Incidents.Manage)))
            .AddPolicy(AccessibilityPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Permissions.Accessibility.Respond)))
            .AddPolicy(AuditPolicy, p => p.RequireAuthenticatedUser()
                .RequireRole(BrightTimeRoles.TenantWideAudit)
                .AddRequirements(new PermissionRequirement(Permissions.Audit.Read)))
            .AddPolicy(StepUp.Policy, p => p.RequireAuthenticatedUser()
                .AddRequirements(new RecentAuthenticationRequirement(TimeSpan.FromMinutes(Math.Max(1, auth.StepUpMinutes)))));
        services.AddSingleton<IAuthorizationHandler, PermissionHandler>();
        services.AddSingleton<IAuthorizationHandler, RecentAuthenticationHandler>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, StepUpResultHandler>();
        services.AddSingleton<IAuthorizationHandler, OrganisationScopeHandler>();
        services.AddSingleton<IAuthorizationHandler, BrightTime.Hosting.Auth.ClearanceGateHandler>();

        if (canSignIn)
        {
            // By host, each tenant's address comes from its primary domain. A fixed tenant has
            // no domain to ask, so its address is configured.
            if (tenancy.Mode == TenancyMode.Fixed
                && (auth.PublicBaseUrl is not { IsAbsoluteUri: true } fixedUrl
                    || (fixedUrl.Scheme != Uri.UriSchemeHttps && !environment.IsDevelopment())))
            {
                throw new InvalidOperationException(
                    "Auth:PublicBaseUrl must be the site's absolute https address when sign-in is enabled for a fixed tenant; reset links are built from it.");
            }

            services.AddKeyedDataSource(AuthDataSourceKey, auth.ConnectionString!);
            services.AddSingleton(sp => new AccountReader(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey)));
            services.AddSingleton(sp => new PasswordAccounts(
                sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
            services.AddScoped<BrightTimePrincipalFactory>();
            services.AddSingleton(sp => new AccountProvisioning(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey)));
            // Asking to delete one's account here signs out everywhere, the app too (D167).
            services.AddSingleton(sp => new TokenSessions(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
            services.AddScoped<AccountClaims>();

            // WebAuthn's relying party is the tenant's own address, as for reset links: the
            // browser checks each passkey against it, so a phishing site cannot use one. Per
            // request, because each tenant is its own relying party.
            services.AddScoped<IFido2>(sp =>
            {
                SiteContext site = sp.GetRequiredService<SiteContext>();
                Uri siteUrl = site.BaseUrl ?? throw new InvalidOperationException("Passkeys need the tenant's address, and this request has none.");
                return new Fido2(new Fido2Configuration
                {
                    RPID = siteUrl.Host,
                    RPName = site.Site?.DisplayName ?? "BrightTime",
                    Origins = new HashSet<string>(StringComparer.Ordinal) { siteUrl.GetLeftPart(UriPartial.Authority) },
                    TimestampDriftTolerance = 300_000,
                });
            });
            services.AddSingleton(sp => new AppSignInCodes(
                sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
            services.AddSingleton(sp => new ExternalLogins(
                sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
            services.AddSingleton(sp => new ExternalLinkCodes(
                sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
            ExternalSignIn.AddProviders(authentication, auth, environment);
            services.AddScoped(sp => new Passkeys(
                sp.GetRequiredService<IFido2>(), sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));

            if (auth.CheckBreachedPasswords)
            {
                services.AddHttpClient<IBreachedPasswordCheck, PwnedPasswordsCheck>(c =>
                {
                    c.BaseAddress = new Uri("https://api.pwnedpasswords.com/");
                    c.Timeout = TimeSpan.FromSeconds(3);
                    c.DefaultRequestHeaders.Add("Add-Padding", "true");
                });
            }
            else
            {
                services.AddSingleton<IBreachedPasswordCheck, NoBreachedPasswordCheck>();
            }
        }

        services.Configure<AuthOptions>(configuration.GetSection(AuthOptions.SectionName));
        services.AddBrightTimeEmail(configuration);
        if (canSignIn)
        {
            services.AddAccountMail();
        }

        // T21: every authentication route is rate limited per client address, on top of the
        // per-account lockout, so guessing across many accounts is slowed too. The address is
        // the real client's behind a trusted proxy; see ClientNetwork.
        int perMinute = Math.Max(1, auth.SignInAttemptsPerMinute);

        // D128: a report from a public page (the showcase, a shown portfolio) is open to anyone, so
        // it's limited per address too, over an hour. A barrier reported from the accessibility
        // statement (D169) shares the limit.
        int reportsPerHour = Math.Max(1, configuration.GetValue("Moderation:PublicReportsPerHour", 10));

        // D140: a resident's answer to a public survey, by anyone, per address over an hour: enough
        // for a household or a library's computers.
        int surveyAnswersPerHour = Math.Max(1, configuration.GetValue("Surveys:ResponsesPerHour", 30));
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // Say what happened. Left empty, a 429 is re-executed through the not-found page:
            // "the content does not exist", or a 400 when the re-executed POST lacks a token.
            o.OnRejected = async (rejected, cancellationToken) =>
            {
                HttpContext http = rejected.HttpContext;
                if (http.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodePagesFeature>() is { } pages)
                {
                    pages.Enabled = false;
                }

                http.Response.Headers.RetryAfter = "60";
                const string message = "Too many attempts. Wait a minute and try again.";
                if (http.Request.HasJsonContentType())
                {
                    await http.Response.WriteAsJsonAsync(new { error = message }, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    http.Response.ContentType = "text/plain; charset=utf-8";
                    await http.Response.WriteAsync(message, cancellationToken).ConfigureAwait(false);
                }
            };
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
                !HttpMethods.IsPost(http.Request.Method) ? RateLimitPartition.GetNoLimiter("unlimited")
                : IsAuthenticationPath(http.Request.Path)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        ClientNetwork.PartitionKey(http.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
                : IsPublicReportPath(http.Request.Path)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "report:" + ClientNetwork.PartitionKey(http.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = reportsPerHour, Window = TimeSpan.FromHours(1), QueueLimit = 0 })
                : http.Request.Path.StartsWithSegments("/surveys", StringComparison.OrdinalIgnoreCase)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        "survey:" + ClientNetwork.PartitionKey(http.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = surveyAnswersPerHour, Window = TimeSpan.FromHours(1), QueueLimit = 0 })
                : RateLimitPartition.GetNoLimiter("unlimited"));
        });

        if (hasDatabase)
        {
            services.AddScoped<ListingEditor>();
            services.AddScoped<ListingImporter>();
            services.AddScoped<OrganisationReview>();
            services.AddScoped<OrganisationApplications>();
            services.AddScoped<OrganisationSettings>();
            services.AddScoped<OrganisationLogos>();
            services.AddScoped<SiteEditor>();
            services.AddScoped<StaffDirectory>();
            services.AddScoped<BrightTime.Modules.Directory.Clearances.StaffClearances>();
            services.AddScoped<BrightTime.Modules.Directory.Clearances.ClearanceRules>();
            services.AddScoped<BrightTime.Modules.Directory.Contracts.IClearanceGate>(sp => sp.GetRequiredService<BrightTime.Modules.Directory.Clearances.ClearanceRules>());
            services.AddScoped<BrightTime.Modules.Platform.Tenancy.FeatureFlagSettings>();
            services.AddScoped<BrightTime.Modules.Platform.Taxonomy.TaxonomyEditor>();
            services.AddScoped<BrightTime.Modules.Opportunities.Curation.CollectionEditor>();
            services.AddScoped<BrightTime.Modules.Opportunities.Curation.NeighbourhoodPageEditor>();
        }

        return services;
    }

    /// <summary>Sign-out always; development sign-in only where <see cref="ConsoleAvailability.DevelopmentSignIn"/> holds.</summary>
    public static IEndpointRouteBuilder MapBrightTimeSignIn(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // Both endpoints validate the antiforgery token themselves and read the form after:
        // a bound [FromForm] parameter turns a missing token into a 500 rather than a 400, and
        // an endpoint with no form parameter is not validated by the middleware at all.
        endpoints.MapPost("/sign-out", async (HttpContext http, IAntiforgery antiforgery, AuditTrail audit) =>
        {
            if (!await IsValidPostAsync(http, antiforgery).ConfigureAwait(false))
            {
                return Results.BadRequest();
            }

            if (http.User.GetUserId() is { } signedOut)
            {
                audit.Record(AuthAudit.Allowed(AuthAudit.SignOut, new UserId(signedOut)));
            }

            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);
            return Results.LocalRedirect("/");
        });

        if (endpoints.ServiceProvider.GetRequiredService<ConsoleAvailability>().DevelopmentSignIn)
        {
            endpoints.MapPost("/dev/sign-in/as", async (
                HttpContext http,
                IAntiforgery antiforgery,
                ITenantContext tenant,
                BrightTimePrincipalFactory factory,
                IClock clock,
                AuditTrail audit) =>
            {
                if (!await IsValidPostAsync(http, antiforgery).ConfigureAwait(false))
                {
                    return Results.BadRequest();
                }

                IFormCollection form = await http.Request.ReadFormAsync(http.RequestAborted).ConfigureAwait(false);
                if (!Guid.TryParse(form["userId"], out Guid userId))
                {
                    return Results.BadRequest("Choose an account.");
                }

                string? returnUrl = form["returnUrl"];
                ClaimsPrincipal? principal = await factory.CreateAsync(
                    tenant.TenantId, new UserId(userId), new AuthenticationEvent(AuthenticationMethods.Development, clock.UtcNow), http.RequestAborted).ConfigureAwait(false);
                if (principal is null)
                {
                    return Results.BadRequest("That account cannot sign in.");
                }

                audit.Record(AuthAudit.Allowed(AuthAudit.SignIn, new UserId(userId), AuthenticationMethods.Development));
                await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal).ConfigureAwait(false);
                return Results.LocalRedirect(LocalReturnPath(returnUrl, principal));
            });
        }

        return endpoints;
    }

    private static readonly string[] AuthenticationPaths =
    [
        "/sign-in", "/account/forgot", "/account/reset", "/account/claim", "/dev/sign-in/as",
        PasskeyEndpoints.SignInOptionsPath, PasskeyEndpoints.SignInPath,
        PasskeyEndpoints.RegisterOptionsPath, PasskeyEndpoints.RegisterPath,
        ExternalSignIn.StartPath, ExternalSignIn.LinkPath,
        StepUp.ConfirmPage, StepUp.PasskeyOptionsPath, StepUp.PasskeyPath,

        // Not sign-in, but public, and it makes accounts and sends email: limited the same way.
        "/providers/apply",
    ];

    private static bool IsAuthenticationPath(PathString path) =>
        AuthenticationPaths.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>The public pages whose only form is a report (D128).</summary>
    private static bool IsPublicReportPath(PathString path) =>
        path.Equals("/showcase", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/portfolios", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/accessibility", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> IsValidPostAsync(HttpContext http, IAntiforgery antiforgery)
    {
        if (!http.Request.HasFormContentType)
        {
            return false;
        }

        try
        {
            await antiforgery.ValidateRequestAsync(http).ConfigureAwait(false);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }

    /// <summary>A local path only. Anything else, including "//host", goes to the person's console.</summary>
    public static string LocalReturnPath(string? returnUrl, ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        bool local = returnUrl is { Length: > 0 } url
                     && url[0] == '/'
                     && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'))
                     && !url.Contains("://", StringComparison.Ordinal);
        if (local)
        {
            return returnUrl!;
        }

        return principal.HasPermission(Permissions.Listings.Review) ? "/organiser/review" : "/provider";
    }

    /// <summary>
    /// Rebuilds the principal from the database once it is a few minutes old, and rejects it
    /// if the account is gone, inactive, re-stamped or from another tenant.
    /// </summary>
    private static async Task RevalidateAsync(CookieValidatePrincipalContext context)
    {
        ClaimsPrincipal? current = context.Principal;
        ITenantContext tenant = context.HttpContext.RequestServices.GetRequiredService<ITenantContext>();

        if (current?.GetTenantId() != tenant.TenantId.Value || current.GetUserId() is not { } userId)
        {
            await RejectAsync(context).ConfigureAwait(false);
            return;
        }

        DateTimeOffset issued = context.Properties.IssuedUtc ?? DateTimeOffset.MinValue;
        DateTimeOffset now = context.HttpContext.RequestServices.GetRequiredService<IClock>().UtcNow;
        if (now - issued < RevalidateAfter)
        {
            return;
        }

        BrightTimePrincipalFactory? factory = context.HttpContext.RequestServices.GetService<BrightTimePrincipalFactory>();
        ClaimsPrincipal? fresh = factory is null
            ? null
            : await factory.CreateAsync(tenant.TenantId, new UserId(userId), AuthenticationEvent.From(current), context.HttpContext.RequestAborted).ConfigureAwait(false);

        if (fresh is null
            || fresh.FindFirstValue(BrightTimePrincipalFactory.StampClaim) != current.FindFirstValue(BrightTimePrincipalFactory.StampClaim))
        {
            await RejectAsync(context).ConfigureAwait(false);
            return;
        }

        context.ReplacePrincipal(fresh);
        context.ShouldRenew = true;
    }

    private static async Task RejectAsync(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme).ConfigureAwait(false);
    }
}

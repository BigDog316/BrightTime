using System.Threading.RateLimiting;
using BrightTime.Api.Auth;
using BrightTime.Api.Consent;
using BrightTime.Api.Public;
using BrightTime.Hosting.Auditing;
using BrightTime.Hosting.Auth;
using BrightTime.Hosting.Health;
using BrightTime.Hosting.Localisation;
using BrightTime.Hosting.Mail;
using BrightTime.Hosting.Security;
using BrightTime.Hosting.Tenancy;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Attendance.Persistence;
using BrightTime.Modules.Attendance.Records;
using BrightTime.Modules.Community.Messaging;
using BrightTime.Modules.Community.Persistence;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Directory.Persistence;
using BrightTime.Modules.Enrollment.Family;
using BrightTime.Modules.Enrollment.Payments;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.Consent;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Learning.Persistence;
using BrightTime.Modules.Learning.Portfolio;
using BrightTime.Modules.Notifications;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Curation;
using BrightTime.Modules.Opportunities.Details;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.Modules.Opportunities.Personal;
using BrightTime.Modules.Opportunities.Search;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Platform.Media;
using BrightTime.Modules.Platform.Persistence;
using BrightTime.Modules.Platform.Tenancy;
using BrightTime.Reporting;
using BrightTime.SharedKernel.Time;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace BrightTime.Api;

/// <summary>
/// Wires the API host: two logins (the application's and the authentication path's), tenant
/// resolution by host, bearer tokens, the audit trail, account and consent mail, rate limits
/// and health.
/// </summary>
/// <remarks>
/// <c>ConnectionStrings:App</c> logs in as a member of <c>brighttime_app</c>, under the tenant
/// policy and the actor guard. <c>ConnectionStrings:Auth</c> logs in as a member of
/// <c>brighttime_auth</c>, which reads the Identity stores and nothing else; only sign-in,
/// tokens and the principal use it.
/// </remarks>
public static class ApiComposition
{
    public const string SignInLimit = "sign-in";

    /// <summary>Reports of public pages, by anyone (D128): a few an hour per address.</summary>
    public const string PublicReportLimit = "public-reports";

    /// <summary>Anonymous survey answers (D140): enough an hour per address for a household or a library's computers.</summary>
    public const string SurveyResponseLimit = "survey-responses";

    public const string AuthDataSourceKey = "auth";

    public static IServiceCollection AddBrightTimeApi(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        string app = configuration.GetConnectionString("App")
            ?? throw new InvalidOperationException("ConnectionStrings:App is required: a login that is a member of brighttime_app.");
        string auth = configuration.GetConnectionString("Auth")
            ?? throw new InvalidOperationException("ConnectionStrings:Auth is required: a login that is a member of brighttime_auth.");

        TenancyOptions tenancy = configuration.GetSection(TenancyOptions.SectionName).Get<TenancyOptions>() ?? new();
        if (tenancy.Mode == TenancyMode.Host && tenancy.PublicScheme != Uri.UriSchemeHttps && !environment.IsDevelopment())
        {
            throw new InvalidOperationException("Tenancy:PublicScheme must be https outside Development: token issuers are tenants' addresses.");
        }

        services.AddSingleton<IClock>(SystemClock.Instance);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());

        // The application's login, for module contexts, the audit trail, tenant lookup and health.
        services.AddDataSource(app);
        services.AddBrightTimeDbContext<DirectoryDbContext>(app, DirectoryDbContext.SchemaName, DirectoryDbContext.MigrationsHistoryTable);
        services.AddScoped<IDirectoryQueries, DirectoryQueries>();

        // The public read surface: the same services as the web's finder pages. Module contexts
        // read under the tenant's RLS as brighttime_app; only the search steps into
        // brighttime_finder (D13).
        services.AddBrightTimeDbContext<OpportunitiesDbContext>(app, OpportunitiesDbContext.SchemaName, OpportunitiesDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<PlatformDbContext>(app, PlatformDbContext.SchemaName, PlatformDbContext.MigrationsHistoryTable);
        services.AddScoped<PlatformQueries>();
        services.AddScoped<ITaxonomyQueries>(sp => sp.GetRequiredService<PlatformQueries>());
        services.AddScoped<IGeographyQueries>(sp => sp.GetRequiredService<PlatformQueries>());
        // nearAddress (D183): geocoded in the request by the county's own geocoder, or not at all.
        BrightTime.Modules.Platform.Geocoding.GeocodingServices.AddGeocoding(services, configuration);
        services.AddScoped<IFeatureFlags>(sp => sp.GetRequiredService<PlatformQueries>());

        // The county's clearance rules (D99), which the gate on organisation-scoped checks asks.
        services.AddScoped<BrightTime.Modules.Directory.Clearances.ClearanceRules>();
        services.AddScoped<IClearanceGate>(sp => sp.GetRequiredService<BrightTime.Modules.Directory.Clearances.ClearanceRules>());
        services.AddSingleton<IListingFinder>(sp => new SqlListingFinder(sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<IClock>()));
        services.AddScoped<IListingDetails, SqlListingDetails>();
        services.AddScoped<IListingOccurrences, ListingOccurrences>();
        services.AddScoped<ISessionFeeds, SessionFeeds>();
        services.AddScoped<ICurationQueries, CurationQueries>();
        services.AddScoped<IOrganisationProfiles, OrganisationProfiles>();
        services.AddScoped<PersonalFinder>();
        services.AddScoped<ListingReminders>();

        // Guardianship and consent: the identity context as brighttime_app, under the tenant's RLS
        // and the actor guard; who is whose guardian is decided by Guardianship itself (D4).
        services.AddBrightTimeDbContext<IdentityDbContext>(app, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
        services.AddScoped<IIdentityQueries, IdentityQueries>();
        services.AddScoped<Guardianship>();
        services.AddScoped<AccountClaims>();
        services.AddScoped<AccountTerms>();

        // Notifications: devices, preferences and the inbox. Push tokens are encrypted under the
        // tenant's data key (D32).
        services.AddBrightTimeDbContext<NotificationsDbContext>(app, NotificationsDbContext.SchemaName, NotificationsDbContext.MigrationsHistoryTable);
        services.AddFieldEncryption(configuration, environment.IsDevelopment());
        services.AddNotifications();
        // Reminders by text (D188): the phone is Identity's, the rest is here; Twilio's callbacks too.
        services.AddScoped<IAccountPhones, BrightTime.Modules.Identity.Consent.AccountPhoneStore>();
        services.AddTexts(configuration);

        // Enrollment (M3a): the family profile, owned by its account and encrypted under the
        // tenant's data key (D32, D43).
        services.AddBrightTimeDbContext<EnrollmentDbContext>(app, EnrollmentDbContext.SchemaName, EnrollmentDbContext.MigrationsHistoryTable);
        // Stripe when it is configured (Q6, D56), else the manual gateway; AddEnrollment only fills the gap.
        services.AddPaymentGateway(configuration);
        services.AddEnrollment();

        // Attendance (M3b): where a named child was at a given hour, so every read is audited and
        // the staff note encrypted (D49).
        services.AddBrightTimeDbContext<AttendanceDbContext>(app, AttendanceDbContext.SchemaName, AttendanceDbContext.MigrationsHistoryTable);
        services.AddAttendance();
        // Reports are rendered in the request (D57), under the deployment's QuestPDF licence.
        services.AddProviderReports(configuration);

        // Learning (M4): the young person's portfolio, built from their attendance (D65).
        services.AddBrightTimeDbContext<LearningDbContext>(app, LearningDbContext.SchemaName, LearningDbContext.MigrationsHistoryTable);
        services.AddLearning();
        // A young person's project pictures are kept in the media store (D104).
        services.AddMediaLibrary();

        // Workforce (M6): mentors' profiles, and the search organisations' staff make (D129).
        services.AddBrightTimeDbContext<BrightTime.Modules.Workforce.Persistence.WorkforceDbContext>(app,
            BrightTime.Modules.Workforce.Persistence.WorkforceDbContext.SchemaName, BrightTime.Modules.Workforce.Persistence.WorkforceDbContext.MigrationsHistoryTable);
        BrightTime.Modules.Workforce.Mentors.WorkforceServices.AddWorkforce(services);

        // Landscape (M7): the county's asset inventory (D137).
        services.AddBrightTimeDbContext<BrightTime.Modules.Landscape.Persistence.LandscapeDbContext>(app,
            BrightTime.Modules.Landscape.Persistence.LandscapeDbContext.SchemaName, BrightTime.Modules.Landscape.Persistence.LandscapeDbContext.MigrationsHistoryTable);
        BrightTime.Modules.Landscape.Assets.LandscapeServices.AddLandscape(services);
        services.AddScoped<ISupplyQueries, SupplyQueries>();
        services.AddBrightTimeDbContext<BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext>(app,
            BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext.SchemaName, BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext.MigrationsHistoryTable);
        BrightTime.Rollup.RollupServices.AddAnalyticsRollup(services);

        // Partners' keys on the public API and its request counts (D149).
        services.AddScoped<BrightTime.Modules.Platform.Clients.ApiClients>();
        services.AddScoped<BrightTime.Modules.Platform.Contracts.IApiClientDirectory>(sp => sp.GetRequiredService<BrightTime.Modules.Platform.Clients.ApiClients>());
        services.AddBrightTimeDbContext<BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext>(app,
            BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext.SchemaName, BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext.MigrationsHistoryTable);
        BrightTime.Modules.Integrations.IntegrationsServices.AddIntegrations(services);
        BrightTime.Modules.Integrations.IntegrationsServices.AddApiTraffic(services);
        services.AddScoped<Me.RecordLog>();
        services.AddScoped<Me.Schedule>();

        // Messaging (M3b): conversations with families, never a pair with a minor (D53, T1).
        services.AddBrightTimeDbContext<CommunityDbContext>(app, CommunityDbContext.SchemaName, CommunityDbContext.MigrationsHistoryTable);
        services.AddCommunity();
        BrightTime.Modules.Identity.Moderation.SuspensionModule.AddAccountSuspensions(services);

        // A person's requests about their data (D163): the copy is made here, from every module's
        // section, so each module that keeps records about people says what's theirs.
        BrightTime.Modules.Identity.Rights.SubjectRequestModule.AddSubjectRequests(services);
        services.AddScoped<Me.SubjectCopies>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Identity.Rights.IdentitySubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Directory.Privacy.DirectorySubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Opportunities.Privacy.OpportunitiesSubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Enrollment.Privacy.EnrollmentSubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Attendance.Privacy.AttendanceSubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Notifications.Privacy.NotificationsSubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Community.Privacy.CommunitySubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Learning.Privacy.LearningSubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Workforce.Privacy.WorkforceSubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Landscape.Privacy.LandscapeSubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Analytics.Privacy.AnalyticsSubjectData>();
        services.AddScoped<ISubjectData, BrightTime.Modules.Integrations.Privacy.IntegrationsSubjectData>();
        // What would hold a deletion, asked when it's asked for (D164); the worker carries it out.
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Identity.Rights.IdentitySubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Directory.Privacy.DirectorySubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Opportunities.Privacy.OpportunitiesSubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Enrollment.Privacy.EnrollmentSubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Attendance.Privacy.AttendanceSubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Notifications.Privacy.NotificationsSubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Community.Privacy.CommunitySubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Learning.Privacy.LearningSubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Workforce.Privacy.WorkforceSubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Landscape.Privacy.LandscapeSubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Analytics.Privacy.AnalyticsSubjectErasure>();
        services.AddScoped<ISubjectErasure, BrightTime.Modules.Integrations.Privacy.IntegrationsSubjectErasure>();

        // The authentication path's login: Identity stores only.
        services.AddKeyedDataSource(AuthDataSourceKey, auth);
        services.AddSingleton(sp => new AccountReader(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey)));
        services.AddSingleton(sp => new PasswordAccounts(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new TokenSessions(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new AccountProvisioning(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey)));
        services.AddSingleton(sp => new AppSignInCodes(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new ExternalLinkCodes(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new ExternalLogins(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
        services.AddScoped<BrightTimePrincipalFactory>();

        // New passwords set from the app (a reset, a claim) are checked against Have I Been Pwned's
        // list by hash prefix, as the web's are, when Auth:CheckBreachedPasswords is on.
        if (configuration.GetValue<bool>("Auth:CheckBreachedPasswords"))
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

        // Passkeys (D38): the web's store, with this request's region as the relying party and
        // the app's origins besides; the options a ceremony started with are sealed by data
        // protection, whose key ring every instance shares (D39).
        services.Configure<ApiPasskeyOptions>(configuration.GetSection(ApiPasskeyOptions.SectionName));
        services.AddScoped(sp => PasskeyEndpoints.Fido2For(sp.GetRequiredService<SiteContext>(), sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ApiPasskeyOptions>>().Value));
        services.AddScoped(sp => new Passkeys(sp.GetRequiredService<Fido2NetLib.IFido2>(), sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSourceKey), sp.GetRequiredService<IClock>()));
        services.AddBrightTimeDataProtection(configuration, "BrightTime.Api", environment.IsDevelopment(), hasDatabase: true);

        // Account and consent mail (Email:*), composed from the shared catalogue with the
        // tenant's wording, and sent after the response.
        services.AddBrightTimeText(hasDatabase: true);
        services.AddBrightTimeEmail(configuration);
        services.AddAccountMail();

        services.Configure<TenancyOptions>(configuration.GetSection(TenancyOptions.SectionName));
        services.AddSingleton(sp => new SqlTenantLookup(sp.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<ITenantLookup>(sp => new CachedTenantLookup(sp.GetRequiredService<SqlTenantLookup>()));
        services.AddScoped<SiteContext>();

        services.AddClientNetwork(configuration);
        services.AddBrightTimeAudit(configuration, environment, hasDatabase: true);
        services.AddBrightTimeHealth(configuration, hasDatabase: true);
        services.AddProblemDetails();
        services.AddOpenApi();

        AddTokens(services, configuration, environment);

        // A county's August opening queues its application writes rather than exhausting the pool (D155).
        services.AddSingleton(_ => new Applications.RegistrationAdmission(
            configuration.GetSection(Applications.RegistrationAdmissionOptions.SectionName).Get<Applications.RegistrationAdmissionOptions>() ?? new()));

        int publicPerMinute = Math.Max(1, configuration.GetValue("Api:PublicRequestsPerMinute", 300));
        int perMinute = Math.Max(1, configuration.GetValue("Auth:SignInAttemptsPerMinute", 10));
        int reportsPerHour = Math.Max(1, configuration.GetValue("Moderation:PublicReportsPerHour", 10));
        int surveyAnswersPerHour = Math.Max(1, configuration.GetValue("Surveys:ResponsesPerHour", 30));
        int suggestionsPerMinute = Math.Max(1, configuration.GetValue("Api:AddressSuggestionsPerMinute", 120));
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (rejected, ct) =>
            {
                rejected.HttpContext.Response.Headers.RetryAfter = "60";
                return ValueTask.CompletedTask;
            };
            // A partner's key is limited at its own rate (D149), keyed with the rate so a changed limit starts afresh; anonymous calls by network.
            o.AddPolicy(PublicEndpoints.RateLimit, http => ApiKeyMiddleware.ClientOf(http) is { } client
                ? RateLimitPartition.GetFixedWindowLimiter(
                    "client:" + client.Id.ToString("N") + ":" + client.RatePerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = client.RatePerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
                : RateLimitPartition.GetFixedWindowLimiter(
                    ClientNetwork.PartitionKey(http.Connection.RemoteIpAddress),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = publicPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(SignInLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                ClientNetwork.PartitionKey(http.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(PublicReportLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                ClientNetwork.PartitionKey(http.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = reportsPerHour, Window = TimeSpan.FromHours(1), QueueLimit = 0 }));
            // Address suggestions (D192) reach the county's Nominatim on every call: by network, as the search is.
            o.AddPolicy(Public.GeocodeEndpoints.RateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                ClientNetwork.PartitionKey(http.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = suggestionsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(SurveyResponseLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                ClientNetwork.PartitionKey(http.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = surveyAnswersPerHour, Window = TimeSpan.FromHours(1), QueueLimit = 0 }));
        });

        return services;
    }

    private static void AddTokens(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        TokenOptions options = configuration.GetSection(TokenOptions.SectionName).Get<TokenOptions>() ?? new();
        var tokens = new AccessTokens(options, options.Keys(environment.IsDevelopment()));
        services.AddSingleton(options);
        services.AddSingleton(tokens);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IHttpContextAccessor>((o, accessor) =>
            {
                o.MapInboundClaims = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    // The issuer is the request's own tenant's address: a token from another
                    // tenant is refused before its tenant claim is even read.
                    ValidateIssuer = true,
                    IssuerValidator = (issuer, _, _) =>
                        accessor.HttpContext?.RequestServices.GetRequiredService<SiteContext>().BaseUrl?.AbsoluteUri == issuer
                            ? issuer
                            : throw new SecurityTokenInvalidIssuerException("The token was issued by another site."),
                    ValidAudience = TokenOptions.Audience,
                    IssuerSigningKeys = tokens.VerificationKeys,
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                };
                o.Events = new JwtBearerEvents { OnTokenValidated = BearerPrincipal.ValidateAsync };
            });
        services.AddAuthorizationBuilder()
            .AddPolicy(ConsentEndpoints.AttestPolicy, p => p.RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(Permissions.Consent.AttestSignedForm)))
            .AddPolicy(PasskeyEndpoints.ManagePolicy, p => p.RequireAuthenticatedUser()
                .AddRequirements(new RecentAuthenticationRequirement(PasskeyEndpoints.StepUpWindow)));
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, RecentAuthenticationHandler>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, PermissionHandler>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, OrganisationScopeHandler>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, BrightTime.Hosting.Auth.ClearanceGateHandler>();
    }
}

using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Security;
using BrightTime.Modules.Attendance.Persistence;
using BrightTime.Modules.Attendance.Records;
using BrightTime.Modules.Community.Messaging;
using BrightTime.Modules.Community.Persistence;
using BrightTime.Modules.Enrollment.Family;
using BrightTime.Modules.Enrollment.Payments;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Learning.Persistence;
using BrightTime.Modules.Learning.Portfolio;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Details;
using BrightTime.Reporting;

namespace BrightTime.Web.Composition;

/// <summary>
/// The provider console's M3 work (D58): registration, attendance, reports and messaging, on the same modules
/// and the same login as the API. Only with a database, as every console page is.
/// </summary>
/// <remarks>
/// The modules run here exactly as they do behind the API: as <c>brighttime_app</c>, under the
/// tenant's RLS and the actor guard, with family data decrypted under the tenant's data key (D32).
/// A console page is one more caller of the same services, not a second implementation.
/// </remarks>
public static class RegistrationServices
{
    public static IServiceCollection AddBrightTimeRegistration(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        FinderOptions bound = configuration.GetSection(FinderOptions.SectionName).Get<FinderOptions>() ?? new();
        if (bound.Mode != FinderMode.Sql)
        {
            return services;
        }

        string connection = bound.ConnectionString!;
        services.AddScoped<IListingOccurrences, ListingOccurrences>();
        services.AddScoped<ISessionFeeds, SessionFeeds>();
        services.AddFieldEncryption(configuration, environment.IsDevelopment());

        services.AddBrightTimeDbContext<EnrollmentDbContext>(connection, EnrollmentDbContext.SchemaName, EnrollmentDbContext.MigrationsHistoryTable);
        services.AddPaymentGateway(configuration);
        services.AddEnrollment();

        // Learning: eligibility's badge and playlist rules (D67), and the shown portfolios and badge
        // checks anyone can open without signing in (D77).
        services.AddBrightTimeDbContext<LearningDbContext>(connection, LearningDbContext.SchemaName, LearningDbContext.MigrationsHistoryTable);
        services.AddLearning();

        services.AddBrightTimeDbContext<AttendanceDbContext>(connection, AttendanceDbContext.SchemaName, AttendanceDbContext.MigrationsHistoryTable);
        services.AddAttendance();
        services.AddProviderReports(configuration);

        // Messaging (D53, D64): who may be messaged is the identity module's to say (consent, restrictions).
        services.AddScoped<IIdentityQueries, IdentityQueries>();
        services.AddBrightTimeDbContext<CommunityDbContext>(connection, CommunityDbContext.SchemaName, CommunityDbContext.MigrationsHistoryTable);
        services.AddCommunity();
        BrightTime.Modules.Identity.Moderation.SuspensionModule.AddAccountSuspensions(services);
        // The county's list of requests about people's data (D163); copies are made by the API.
        // Deletion can be asked for here too (D167), so every module says what would hold one.
        BrightTime.Modules.Identity.Rights.SubjectRequestModule.AddSubjectRequests(services);
        services.AddBrightTimeDbContext<BrightTime.Modules.Notifications.Persistence.NotificationsDbContext>(connection,
            BrightTime.Modules.Notifications.Persistence.NotificationsDbContext.SchemaName,
            BrightTime.Modules.Notifications.Persistence.NotificationsDbContext.MigrationsHistoryTable);
        // Reminders by text, on the account's page (D188).
        services.AddScoped<BrightTime.Modules.Identity.Contracts.IAccountPhones, BrightTime.Modules.Identity.Consent.AccountPhoneStore>();
        BrightTime.Modules.Notifications.NotificationsModule.AddTexts(services, configuration);
        // Stopping a kind of notification email from the link in it (D190), and choosing them on
        // the account's page (D191).
        services.AddScoped<BrightTime.Modules.Notifications.Emails.EmailUnsubscribe>();
        services.AddScoped<BrightTime.Modules.Notifications.NotificationPreferences>();
        AddSubjectErasures(services);

        // Workforce (M6): mentors' profiles, and the search organisations' staff make (D129).
        services.AddBrightTimeDbContext<BrightTime.Modules.Workforce.Persistence.WorkforceDbContext>(connection,
            BrightTime.Modules.Workforce.Persistence.WorkforceDbContext.SchemaName, BrightTime.Modules.Workforce.Persistence.WorkforceDbContext.MigrationsHistoryTable);
        BrightTime.Modules.Workforce.Mentors.WorkforceServices.AddWorkforce(services);

        // Landscape (M7): the county's asset inventory (D137).
        services.AddBrightTimeDbContext<BrightTime.Modules.Landscape.Persistence.LandscapeDbContext>(connection,
            BrightTime.Modules.Landscape.Persistence.LandscapeDbContext.SchemaName, BrightTime.Modules.Landscape.Persistence.LandscapeDbContext.MigrationsHistoryTable);
        BrightTime.Modules.Landscape.Assets.LandscapeServices.AddLandscape(services);
        services.AddScoped<BrightTime.Modules.Opportunities.Contracts.ISupplyQueries, BrightTime.Modules.Opportunities.Details.SupplyQueries>();

        // Analytics (D144): the ecosystem dashboard, and the rollup for working it out on request.
        services.AddBrightTimeDbContext<BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext>(connection,
            BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext.SchemaName, BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext.MigrationsHistoryTable);
        BrightTime.Rollup.RollupServices.AddAnalyticsRollup(services);

        // The public API's partner keys and their traffic (D149).
        services.AddScoped<BrightTime.Modules.Platform.Clients.ApiClients>();
        services.AddBrightTimeDbContext<BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext>(connection,
            BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext.SchemaName, BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext.MigrationsHistoryTable);
        BrightTime.Modules.Integrations.IntegrationsServices.AddIntegrations(services);
        // Widget views are counted under their client, as the API's calls are (D150).
        BrightTime.Modules.Integrations.IntegrationsServices.AddApiTraffic(services);
        services.AddScoped<BrightTime.Modules.Platform.Contracts.IApiClientDirectory>(sp => sp.GetRequiredService<BrightTime.Modules.Platform.Clients.ApiClients>());
        return services;
    }

    /// <summary>
    /// Every module's part of a deletion (D164), as the API and the worker register them; asked
    /// here only for what would hold one. <c>SubjectErasureRegistrationTests</c> holds this list to
    /// every <see cref="BrightTime.Infrastructure.Privacy.ISubjectErasure"/> the modules have.
    /// </summary>
    internal static void AddSubjectErasures(IServiceCollection services)
    {
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Identity.Rights.IdentitySubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Directory.Privacy.DirectorySubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Opportunities.Privacy.OpportunitiesSubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Enrollment.Privacy.EnrollmentSubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Attendance.Privacy.AttendanceSubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Notifications.Privacy.NotificationsSubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Community.Privacy.CommunitySubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Learning.Privacy.LearningSubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Workforce.Privacy.WorkforceSubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Landscape.Privacy.LandscapeSubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Analytics.Privacy.AnalyticsSubjectErasure>();
        services.AddScoped<BrightTime.Infrastructure.Privacy.ISubjectErasure, BrightTime.Modules.Integrations.Privacy.IntegrationsSubjectErasure>();
    }
}

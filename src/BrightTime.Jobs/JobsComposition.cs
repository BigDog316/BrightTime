using BrightTime.Hosting.Localisation;
using BrightTime.Hosting.Mail;
using BrightTime.Hosting.Tenancy;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Attendance.Contracts;
using BrightTime.Modules.Attendance.Persistence;
using BrightTime.Modules.Attendance.Records;
using BrightTime.Modules.Directory.Clearances;
using BrightTime.Modules.Directory.Contracts;
using BrightTime.Modules.Directory.Persistence;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Enrollment.Payments;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Enrollment.Roster;
using BrightTime.Modules.Identity.Consent;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Learning.Persistence;
using BrightTime.Modules.Learning.Portfolio;
using BrightTime.Modules.Notifications;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Details;
using BrightTime.Modules.Opportunities.Editing;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.Modules.Opportunities.Personal;
using BrightTime.Modules.Opportunities.Projection;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Platform.Media;
using BrightTime.Modules.Platform.Persistence;
using BrightTime.SharedKernel.Time;
using Npgsql;

namespace BrightTime.Jobs;

/// <summary>
/// Wires the worker: module contexts on the jobs login, the cross-module queries the handlers
/// need, the job store and runner, and every handler.
/// </summary>
/// <remarks>
/// The connection must log in as a role that is a member of <c>brighttime_jobs</c>. That role is
/// subject to the tenant policy on every table, so each handler sees only its own job's tenant,
/// except on <c>platform.job</c> and <c>platform.outbox_message</c>, where <c>job_worker_claims</c>
/// and <c>outbox_dispatch</c> let it claim and dispatch across tenants.
/// </remarks>
public static class JobsComposition
{
    public const string ConnectionStringName = "Jobs";

    public static IServiceCollection AddBrightTimeWorker(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        string connection = configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException(
                $"ConnectionStrings:{ConnectionStringName} is required: a login that is a member of brighttime_jobs.");

        services.AddSingleton<IClock>(SystemClock.Instance);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());

        services.AddBrightTimeDbContext<OpportunitiesDbContext>(
            connection, OpportunitiesDbContext.SchemaName, OpportunitiesDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<DirectoryDbContext>(
            connection, DirectoryDbContext.SchemaName, DirectoryDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<PlatformDbContext>(
            connection, PlatformDbContext.SchemaName, PlatformDbContext.MigrationsHistoryTable);

        services.AddScoped<IDirectoryQueries, DirectoryQueries>();
        services.AddScoped<PlatformQueries>();
        services.AddScoped<ITaxonomyQueries>(sp => sp.GetRequiredService<PlatformQueries>());
        services.AddScoped<IGeographyQueries>(sp => sp.GetRequiredService<PlatformQueries>());

        // Smaller copies of public images added before D106, made once at the worker's start.
        services.AddMediaSizeJobs();

        services.AddDataSource(connection);
        services.AddSingleton<JobStore>();
        services.Configure<JobRunnerOptions>(configuration.GetSection("Jobs"));
        services.AddSingleton<JobRunner>();
        services.AddHostedService(sp => sp.GetRequiredService<JobRunner>());
        services.Configure<OutboxOptions>(configuration.GetSection("Outbox"));
        services.AddOutboxDispatch();
        services.AddSingleton<AuditPartitionMaintenance>();
        services.AddHostedService(sp => sp.GetRequiredService<AuditPartitionMaintenance>());

        services.AddListingProjection();

        // Guardianship: the capability recompute booked for the day a child's age band changes.
        // Its audit rows have no request behind them, so no client hashes.
        services.AddBrightTimeDbContext<IdentityDbContext>(
            connection, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
        services.AddScoped(sp => new AuditTrail(
            sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>(), sp.GetRequiredService<NpgsqlDataSource>()));
        services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
        services.AddSingleton<IAuditRequestInfo>(NoAuditRequestInfo.Instance);
        services.AddGuardianshipJobs();
        // When the terms change, the self-enrolment they allowed waits for agreement again (D37).
        services.AddHostedService<TermsSweep>();
        services.AddScoped<IIdentityQueries, IdentityQueries>();
        // The phone a reminder is texted to (D188).
        services.AddScoped<IAccountPhones, BrightTime.Modules.Identity.Consent.AccountPhoneStore>();

        // Reminders, and delivering what modules ask to be told: the inbox and pushes. Push tokens are
        // decrypted under the tenant's data key (D32), and pushes are worded from the shared catalogues.
        services.AddReminderJobs();
        services.AddBrightTimeDbContext<NotificationsDbContext>(
            connection, NotificationsDbContext.SchemaName, NotificationsDbContext.MigrationsHistoryTable);
        services.AddFieldEncryption(configuration, environment.IsDevelopment());
        // Values under an older data key, written again under the newest each night (D159).
        services.AddFieldReencryption();
        services.AddBrightTimeText(hasDatabase: true);
        services.AddNotificationDelivery(configuration);

        // What the payment provider reports, applied to the payment (D56).
        services.AddBrightTimeDbContext<EnrollmentDbContext>(
            connection, EnrollmentDbContext.SchemaName, EnrollmentDbContext.MigrationsHistoryTable);
        services.AddPaymentJobs();

        // A young person's participation, kept in step with their attendance (D65). The projector
        // reads enrolments, attendance and listings through their contracts, on the jobs login.
        services.AddBrightTimeDbContext<AttendanceDbContext>(
            connection, AttendanceDbContext.SchemaName, AttendanceDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<LearningDbContext>(
            connection, LearningDbContext.SchemaName, LearningDbContext.MigrationsHistoryTable);
        services.AddScoped<IAttendanceQueries, AttendanceQueries>();
        services.AddScoped<IEnrolmentQueries, EnrolmentQueries>();
        services.AddScoped<IListingOccurrences, ListingOccurrences>();
        services.AddScoped<IListingDetails, SqlListingDetails>();
        // Attendance that finishes a playlist awards its badge here (D91): signed in the vault, under the site's address.
        services.AddSiteAddress(configuration, environment.IsDevelopment());
        services.AddLearningJobs();

        // Staff clearances (D98): the nightly sweep marks lapses and notices expiries; owners and admins
        // get an inbox notice and an email. Mail goes through Email:* as the web's does.
        services.AddClearanceJobs();
        services.AddBrightTimeEmail(configuration);
        services.AddJobHandler<ClearanceMailHandler>();

        // A site's address found by the county's own geocoder (Q7, D183), off the organisation's form;
        // without Geocoding:Nominatim:BaseUrl the sites stay at their neighbourhoods' centres.
        BrightTime.Modules.Platform.Geocoding.GeocodingServices.AddGeocoding(services, configuration);
        BrightTime.Modules.Directory.Provider.SitePlacementJobs.AddSitePlacementJobs(services);

        // An organiser's decision on a listing (D102), emailed to whoever sent it in and the
        // organisation's owners and admins; the title and note are read when it's sent.
        services.AddScoped<IListingDecisions, ListingDecisions>();
        services.AddJobHandler<ListingDecisionMailHandler>();

        // A moderator's suspension ends (D119): the job it booked makes the account active again.
        BrightTime.Modules.Identity.Moderation.SuspensionModule.AddSuspensionJobs(services);
        // A copy of someone's data is removed when its week is up (D163), and an account is deleted
        // when its 14 days are (D164): every module erases its part, Community's too, so the worker
        // has Community's context for this alone.
        BrightTime.Modules.Identity.Rights.SubjectRequestModule.AddSubjectRequestJobs(services);
        // Each completed deletion is written down outside the database (D173), so a restore can't
        // quietly bring the person back: Privacy:ErasureLedger, required outside Development.
        BrightTime.Infrastructure.Privacy.ErasureLedgerRegistration.AddErasureLedger(services, configuration, environment.IsDevelopment());

        // Retention (Q4, D176): each night, each tenant's data past the period its policy sets is
        // deleted, for the classes a module can prune so far; and once a day the worker's own
        // bookkeeping (dispatched messages, finished jobs, old ledger records) is forgotten.
        BrightTime.Modules.Platform.Retention.RetentionJobs.AddRetentionJobs(services);
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Opportunities.Retention.SearchLogPruner>(services);
        // The catalogue's words for correcting misspelt searches, rebuilt from what's published (D197).
        BrightTime.Infrastructure.Retention.RetentionBatches.AddTenantUpkeep<BrightTime.Modules.Opportunities.Retention.SearchWordUpkeep>(services);
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Notifications.Retention.DeliveryPruner>(services);
        // What waited for a daily email that never went, after a week (D196).
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Notifications.Retention.DigestItemPruner>(services);
        // Posts a thread at a time and conversations whole, past their two years, unless reported (D177).
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Community.Retention.PostPruner>(services);
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Community.Retention.MessagePruner>(services);
        // Attendance an enrolment at a time, once its last meeting is past three years; the
        // portfolio's participation built from it is kept as it was (D178).
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<AttendancePruner>(services);
        // Applications, from their last change, held while open or while their enrolment is; one a
        // signed waiver points at is emptied rather than deleted (D179).
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Enrollment.Retention.ApplicationPruner>(services);
        // Survey responses, a whole survey at a time once it's over, barriers with them (D180).
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Landscape.Retention.SurveyResponsePruner>(services);
        // Media, once nothing has pointed at it for the period, with its bytes (D181).
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Platform.Retention.MediaPruner>(services);
        // Households nobody has used for the period: their owner's account is deleted through
        // D164's deletion, after 30 days' notice by email, unless someone signs in (D186).
        BrightTime.Infrastructure.Retention.RetentionBatches.AddRetentionPruner<BrightTime.Modules.Enrollment.Retention.HouseholdPruner>(services);
        services.AddJobHandler<IdleHouseholdMailHandler>();
        BrightTime.Infrastructure.Retention.PlatformRetentionRegistration.AddPlatformRetention(services, configuration);
        services.AddBrightTimeDbContext<BrightTime.Modules.Community.Persistence.CommunityDbContext>(connection,
            BrightTime.Modules.Community.Persistence.CommunityDbContext.SchemaName, BrightTime.Modules.Community.Persistence.CommunityDbContext.MigrationsHistoryTable);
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

        // A critical report (D115), emailed to each of the county's moderators who may decide it,
        // to be taken on within the hour; it names the reason and links to the queue, nothing more.
        services.AddJobHandler<CriticalReportMailHandler>();
        services.AddJobHandler<CriticalPublicReportHandler>();

        // Gig assignments (D132): just after midnight in the county's time, every active one whose
        // clearance or training no longer holds is suspended, and the mentor and the organisation's
        // admins told. The gates are judged as the web judges them: the county's clearance rules,
        // and the training it requires.
        services.AddBrightTimeDbContext<BrightTime.Modules.Workforce.Persistence.WorkforceDbContext>(connection,
            BrightTime.Modules.Workforce.Persistence.WorkforceDbContext.SchemaName, BrightTime.Modules.Workforce.Persistence.WorkforceDbContext.MigrationsHistoryTable);
        services.AddScoped<IFeatureFlags>(sp => sp.GetRequiredService<PlatformQueries>());
        services.AddScoped<ClearanceRules>();
        services.AddScoped<IClearanceGate>(sp => sp.GetRequiredService<ClearanceRules>());
        BrightTime.Modules.Workforce.Mentors.WorkforceServices.AddWorkforce(services);
        BrightTime.Modules.Workforce.Gigs.AssignmentJobs.AddAssignmentJobs(services);

        // Workforce's morning notices (D136): training about to run out, or just run out, told to the
        // adult in the inbox and by email; and on Mondays, hours waiting told to those who approve them.
        BrightTime.Modules.Workforce.Training.WorkforceNoticeJobs.AddWorkforceNoticeJobs(services);
        services.AddJobHandler<TrainingMailHandler>();

        // Supply against need (D141): at two each morning in the county's time, the programs running
        // in the next 90 days are counted against the census in each neighbourhood.
        services.AddBrightTimeDbContext<BrightTime.Modules.Landscape.Persistence.LandscapeDbContext>(connection,
            BrightTime.Modules.Landscape.Persistence.LandscapeDbContext.SchemaName, BrightTime.Modules.Landscape.Persistence.LandscapeDbContext.MigrationsHistoryTable);
        services.AddScoped<ISupplyQueries, SupplyQueries>();
        BrightTime.Modules.Landscape.Supply.SupplyJobs.AddSupplyJobs(services);

        // The analytics rollup (D144): at half past one each morning, attendance, seats and waitlists
        // are read through the modules' contracts and stored as pseudonymous facts for the dashboards.
        services.AddBrightTimeDbContext<BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext>(connection,
            BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext.SchemaName, BrightTime.Modules.Analytics.Persistence.AnalyticsDbContext.MigrationsHistoryTable);
        BrightTime.Rollup.RollupServices.AddRollupJobs(services);

        // District agreements (D158): a quarter past midnight in the county's time, connections whose
        // agreement has run out are switched off, and the organisers who look after them told.
        services.AddBrightTimeDbContext<BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext>(connection,
            BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext.SchemaName, BrightTime.Modules.Integrations.Persistence.IntegrationsDbContext.MigrationsHistoryTable);
        BrightTime.Modules.Integrations.IntegrationsServices.AddDistrictJobs(services);

        // Partners' API keys (D205): twenty past midnight in the county's time, the organisers who look
        // after keys are told of those that run out within two weeks, and of those that just have.
        services.AddScoped<BrightTime.Modules.Platform.Clients.ApiClients>();
        services.AddScoped<IApiClientDirectory>(sp => sp.GetRequiredService<BrightTime.Modules.Platform.Clients.ApiClients>());
        BrightTime.Modules.Integrations.IntegrationsServices.AddApiKeyJobs(services);

        // And each key's contact, by email, once for each last day (D206).
        services.AddScoped<IApiKeyLetters>(sp => sp.GetRequiredService<BrightTime.Modules.Platform.Clients.ApiClients>());
        services.AddJobHandler<BrightTime.Hosting.Mail.ApiKeyExpiryMailHandler>();

        // The OneRoster sync (D160): each night at half past four in the county's time, and when an
        // organiser asks, a connection that's on reads its district's students and finds them among
        // the households families made. It never makes one.
        services.AddScoped<IRosterMatching, BrightTime.Modules.Enrollment.Family.RosterMatching>();
        BrightTime.Modules.Integrations.IntegrationsServices.AddRosterSync(services);

        // Security incidents (D165): reminders of the deadline to tell each district, a families'
        // notice put in each person's app, and the emails to districts' privacy contacts and adults.
        BrightTime.Modules.Integrations.IntegrationsServices.AddIncidentJobs(services);
        services.AddJobHandler<IncidentDistrictMailHandler>();
        services.AddJobHandler<IncidentFamilyMailHandler>();

        return services;
    }
}

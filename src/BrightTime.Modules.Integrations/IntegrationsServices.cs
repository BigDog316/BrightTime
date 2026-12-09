using BrightTime.Infrastructure.Jobs;
using BrightTime.Modules.Integrations.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Modules.Integrations;

public static class IntegrationsServices
{
    /// <summary>
    /// The Integrations module (D149): the public API's request counts, widgets (D150), district
    /// connections (D158) and the register of security incidents (D165). Needs the Integrations context.
    /// </summary>
    public static IServiceCollection AddIntegrations(this IServiceCollection services)
    {
        services.AddScoped<Traffic.ApiRequestMetrics>();
        services.AddScoped<Widgets.WidgetConfigs>();
        services.AddScoped<Districts.DistrictConnections>();
        services.AddScoped<Incidents.SecurityIncidents>();
        services.AddScoped<IIncidentNotices>(sp => sp.GetRequiredService<Incidents.SecurityIncidents>());
        return services;
    }

    /// <summary>
    /// The worker's part of security incidents (D165): the deadline reminders, sending a families'
    /// notice, and what the host's mail jobs read. Needs the Integrations context, identity and
    /// Enrollment queries; the mail jobs themselves are the host's.
    /// </summary>
    public static IServiceCollection AddIncidentJobs(this IServiceCollection services)
    {
        services.AddScoped<Incidents.SecurityIncidents>();
        services.AddScoped<IIncidentNotices>(sp => sp.GetRequiredService<Incidents.SecurityIncidents>());
        services.AddJobHandler<Incidents.IncidentDeadlineHandler>();
        services.AddJobHandler<Incidents.IncidentFamiliesHandler>();
        return services;
    }

    /// <summary>
    /// The nightly look at district agreements (D158) and its booking at the worker's start, with
    /// removing and ageing district data (D161). Needs the Integrations context, flags, geography and
    /// identity queries, and Enrollment's <c>IRosterMatching</c>.
    /// </summary>
    public static IServiceCollection AddDistrictJobs(this IServiceCollection services)
    {
        services.AddScoped<Districts.DistrictConnections>();
        services.AddScoped<Districts.DistrictDataRetention>();
        services.AddJobHandler<Districts.DistrictAgreementSweepHandler>();
        services.AddJobHandler<Districts.DistrictPurgeHandler>();
        services.AddHostedService<Districts.DistrictAgreementSweepScheduler>();
        return services;
    }

    /// <summary>
    /// The nightly look at partners' API keys (D205): its job and the booking at the worker's start.
    /// Needs the Integrations context, identity queries and Platform's <c>IApiClientDirectory</c>.
    /// </summary>
    public static IServiceCollection AddApiKeyJobs(this IServiceCollection services)
    {
        services.AddJobHandler<ApiKeys.ApiKeyExpirySweepHandler>();
        services.AddHostedService<ApiKeys.ApiKeyExpirySweepScheduler>();
        return services;
    }

    /// <summary>
    /// The roster sync, OneRoster (D160), Ed-Fi (D166) and OneRoster files over SFTP (D170): its job, the nightly booking at the worker's start, and the clients.
    /// Needs the Integrations context, flags, geography and identity queries, field encryption and
    /// Enrollment's <c>IRosterMatching</c>.
    /// </summary>
    public static IServiceCollection AddRosterSync(this IServiceCollection services)
    {
        services.AddScoped<Districts.DistrictConnections>();
        services.AddHttpClient<OneRoster.OneRosterClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
            c.MaxResponseContentBufferSize = 64L * 1024 * 1024;
        });
        services.AddHttpClient<EdFi.EdFiClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
            c.MaxResponseContentBufferSize = 64L * 1024 * 1024;
        });
        services.AddScoped<EdFi.EdFiRoster>();
        services.AddSingleton<OneRoster.IRosterFileDrop, OneRoster.SftpRosterDrop>();
        services.AddScoped<OneRoster.OneRosterFiles>();
        services.AddScoped<OneRoster.RosterSync>();
        services.AddJobHandler<OneRoster.RosterSyncHandler>();
        services.AddHostedService<OneRoster.RosterSyncScheduler>();
        return services;
    }

    /// <summary>Counting public calls in memory and writing them every few seconds (D149): the API host, and the website for widget views (D150).</summary>
    public static IServiceCollection AddApiTraffic(this IServiceCollection services)
    {
        services.AddSingleton<Traffic.ApiTrafficCounter>();
        services.AddSingleton<Traffic.ApiTrafficFlusher>();
        services.AddHostedService(sp => sp.GetRequiredService<Traffic.ApiTrafficFlusher>());
        return services;
    }
}

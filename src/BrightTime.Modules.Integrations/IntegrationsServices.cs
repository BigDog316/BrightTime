using BrightTime.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Modules.Integrations;

public static class IntegrationsServices
{
    /// <summary>The Integrations module (D149): the public API's request counts, widgets (D150) and district connections (D158). Needs the Integrations context.</summary>
    public static IServiceCollection AddIntegrations(this IServiceCollection services)
    {
        services.AddScoped<Traffic.ApiRequestMetrics>();
        services.AddScoped<Widgets.WidgetConfigs>();
        services.AddScoped<Districts.DistrictConnections>();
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
    /// The OneRoster sync (D160): its job, the nightly booking at the worker's start, and the client.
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

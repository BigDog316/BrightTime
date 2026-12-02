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

    /// <summary>The nightly look at district agreements (D158) and its booking at the worker's start. Needs the Integrations context, flags, geography and identity queries.</summary>
    public static IServiceCollection AddDistrictJobs(this IServiceCollection services)
    {
        services.AddScoped<Districts.DistrictConnections>();
        services.AddJobHandler<Districts.DistrictAgreementSweepHandler>();
        services.AddHostedService<Districts.DistrictAgreementSweepScheduler>();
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

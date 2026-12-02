using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Modules.Integrations;

public static class IntegrationsServices
{
    /// <summary>The Integrations module (D149): the public API's request counts so far. Needs the Integrations context.</summary>
    public static IServiceCollection AddIntegrations(this IServiceCollection services)
    {
        services.AddScoped<Traffic.ApiRequestMetrics>();
        services.AddScoped<Widgets.WidgetConfigs>();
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

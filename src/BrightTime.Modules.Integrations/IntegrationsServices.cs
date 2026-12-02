using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Modules.Integrations;

public static class IntegrationsServices
{
    /// <summary>The Integrations module (D149): the public API's request counts so far. Needs the Integrations context.</summary>
    public static IServiceCollection AddIntegrations(this IServiceCollection services)
    {
        services.AddScoped<Traffic.ApiRequestMetrics>();
        return services;
    }
}

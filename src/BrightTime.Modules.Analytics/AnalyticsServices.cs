using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Modules.Analytics;

public static class AnalyticsServices
{
    /// <summary>The Analytics module (D144): the facts writer and the ecosystem dashboard. Needs the Analytics context, Platform's queries and the blind indexer.</summary>
    public static IServiceCollection AddAnalytics(this IServiceCollection services)
    {
        services.AddScoped<Facts.AnalyticsFacts>();
        services.AddScoped<Dashboards.EcosystemDashboard>();
        services.AddScoped<Research.ResearchExports>();
        return services;
    }
}

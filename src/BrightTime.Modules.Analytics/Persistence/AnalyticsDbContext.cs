using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Analytics.Persistence;

/// <summary>
/// The Analytics module's context (D144): the nightly rollups and what dashboards read from them.
/// It maps no entities: facts are written and read in bulk with SQL, under the tenant policy like
/// every other context, and no table here holds a direct identifier.
/// </summary>
public sealed class AnalyticsDbContext(DbContextOptions<AnalyticsDbContext> options, ITenantContext tenantContext)
    : BrightTimeDbContext(options, tenantContext)
{
    public const string SchemaName = "analytics";
    public const string MigrationsHistoryTable = "__ef_migrations_analytics";

    public override string Schema => SchemaName;
}

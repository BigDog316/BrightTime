using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Integrations.Persistence;

/// <summary>
/// The Integrations module's context (D149): the public API's request counts so far; district
/// rostering, imports and widgets later. It maps no entities: counts are written and read in bulk
/// with SQL, under the tenant policy like every other context.
/// </summary>
public sealed class IntegrationsDbContext(DbContextOptions<IntegrationsDbContext> options, ITenantContext tenantContext)
    : BrightTimeDbContext(options, tenantContext)
{
    public const string SchemaName = "integration";
    public const string MigrationsHistoryTable = "__ef_migrations_integration";

    public override string Schema => SchemaName;
}

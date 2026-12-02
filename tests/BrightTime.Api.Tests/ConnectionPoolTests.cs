using System.Reflection;
using BrightTime.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;

namespace BrightTime.Api.Tests;

/// <summary>
/// One pool per connection string in the API (D156): every module context the host composes
/// draws on the host's own <see cref="NpgsqlDataSource"/>, the one the audit trail, tenant
/// lookup and health use, so the application login's connections never pass one Maximum Pool
/// Size. Before D156 EF made a second pool beside it.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class ConnectionPoolTests(ApiFixture api)
{
    [Fact]
    public async Task Every_module_context_uses_the_hosts_own_data_source()
    {
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

        await using AsyncServiceScope scope = api.Factory.Services.CreateAsyncScope();
        NpgsqlDataSource host = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();

        List<string> checkedContexts = [];
        foreach (Type type in ContextTypes())
        {
            if (scope.ServiceProvider.GetService(type) is not DbContext context)
            {
                continue;
            }

            // The provider's options carry the data source a context opens from; it has no public reader.
#pragma warning disable EF1001 // Internal EF Core API usage: the only place the data source is visible.
            System.Data.Common.DbDataSource? used = context.GetService<IDbContextOptions>().FindExtension<NpgsqlOptionsExtension>()?.DataSource;
#pragma warning restore EF1001

            used.ShouldBeSameAs(host, $"{type.Name} has a pool of its own.");
            checkedContexts.Add(type.Name);
        }

        // The API composes most modules' contexts; a scan that finds few has stopped looking.
        checkedContexts.Count.ShouldBeGreaterThanOrEqualTo(10, string.Join(", ", checkedContexts));

        // The authentication path's login is its own pool, from the same registry: one per login.
        NpgsqlDataSource auth = scope.ServiceProvider.GetRequiredKeyedService<NpgsqlDataSource>(ApiComposition.AuthDataSourceKey);
        auth.ShouldNotBeSameAs(host);
        scope.ServiceProvider.GetRequiredService<DataSources>().Count.ShouldBe(2);
    }

    private static IEnumerable<Type> ContextTypes() =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name?.StartsWith("BrightTime.", StringComparison.Ordinal) == true)
            .SelectMany(Loadable)
            .Where(t => t is { IsAbstract: false, IsClass: true } && t.IsSubclassOf(typeof(BrightTimeDbContext)));

    private static Type[] Loadable(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return [.. e.Types.OfType<Type>()];
        }
    }
}

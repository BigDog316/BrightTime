using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace BrightTime.Infrastructure.Persistence;

/// <summary>
/// One <see cref="NpgsqlDataSource"/>, and so one connection pool, per connection string in the
/// process (D156). Module contexts and the code that opens connections itself (the audit
/// trail, tenant lookup, jobs, the finder's search) draw on the same pool, so a login's
/// connections in a process never pass its Maximum Pool Size. Before D156 EF made its own pool
/// beside the host's data source and a process could hold twice the budget.
/// </summary>
/// <remarks>
/// Sharing is safe because nothing outlives a transaction on a connection: the tenant and
/// actor are set with <c>set_config(..., true)</c>, and Npgsql resets a connection's session
/// when it goes back to the pool. Every data source maps PostGIS to NetTopologySuite, as
/// the module contexts need.
/// </remarks>
public sealed class DataSources : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<NpgsqlDataSource>> _sources = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>The pool for <paramref name="connectionString"/>, made the first time it is asked for.</summary>
    public NpgsqlDataSource For(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // The same settings written two ways are the same pool.
        string key = new NpgsqlConnectionStringBuilder(connectionString).ConnectionString;
        return _sources.GetOrAdd(key, static k => new Lazy<NpgsqlDataSource>(() =>
        {
            NpgsqlDataSourceBuilder builder = new(k);
            builder.UseNetTopologySuite();
            return builder.Build();
        })).Value;
    }

    /// <summary>How many pools this process has made; one per connection string.</summary>
    public int Count => _sources.Count;

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        foreach (Lazy<NpgsqlDataSource> source in _sources.Values)
        {
            if (source.IsValueCreated)
            {
                source.Value.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (Lazy<NpgsqlDataSource> source in _sources.Values)
        {
            if (source.IsValueCreated)
            {
                await source.Value.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}

/// <summary>Registers a host's data sources through the process's <see cref="DataSources"/>.</summary>
public static class DataSourceRegistration
{
    /// <summary>Adds the process's pools, once.</summary>
    public static IServiceCollection AddDataSources(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<DataSources>();
        return services;
    }

    /// <summary>
    /// Registers <paramref name="connectionString"/>'s pool as the host's <see cref="NpgsqlDataSource"/>:
    /// the same pool the module contexts on that string use.
    /// </summary>
    public static IServiceCollection AddDataSource(this IServiceCollection services, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddDataSources();

        // The container disposes it as well as the registry; a data source's dispose is idempotent.
        services.AddSingleton(sp => sp.GetRequiredService<DataSources>().For(connectionString));
        return services;
    }

    /// <summary>As <see cref="AddDataSource"/>, under <paramref name="key"/>.</summary>
    public static IServiceCollection AddKeyedDataSource(this IServiceCollection services, object key, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddDataSources();
        services.AddKeyedSingleton(key, (sp, _) => sp.GetRequiredService<DataSources>().For(connectionString));
        return services;
    }
}

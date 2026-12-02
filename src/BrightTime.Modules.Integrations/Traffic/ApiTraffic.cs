using System.Collections.Concurrent;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BrightTime.Modules.Integrations.Traffic;

/// <summary>
/// Public calls counted in memory until <see cref="ApiTrafficFlusher"/> adds them to
/// <c>integration.api_request_metric</c> (D149): the API host's public routes, and the website's
/// widget views (D150). Keys are bounded: tenants, clients, minutes since
/// the last flush, route patterns and five status classes.
/// </summary>
public sealed class ApiTrafficCounter
{
    private ConcurrentDictionary<(Guid Tenant, Guid? Client, DateTimeOffset Minute, string Endpoint, short Class), int> _counts = new();

    public void Count(Guid tenantId, Guid? clientId, DateTimeOffset at, string endpoint, int status)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        DateTimeOffset minute = new(at.UtcTicks - (at.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
        _counts.AddOrUpdate((tenantId, clientId, minute, endpoint, ApiStatusClasses.Of(status)), 1, (_, n) => n + 1);
    }

    /// <summary>What's been counted since the last take, by tenant; counting goes on into a fresh set.</summary>
    public IReadOnlyDictionary<Guid, List<ApiRequestCount>> Take()
    {
        ConcurrentDictionary<(Guid Tenant, Guid? Client, DateTimeOffset Minute, string Endpoint, short Class), int> taken = Interlocked.Exchange(ref _counts, new());
        return taken.GroupBy(c => c.Key.Tenant).ToDictionary(
            g => g.Key,
            g => g.Select(c => new ApiRequestCount(c.Key.Client, c.Key.Minute, c.Key.Endpoint, c.Key.Class, c.Value)).ToList());
    }
}

/// <summary>
/// Adds the counted public calls to each tenant's rows every <c>PublicApi:FlushSeconds</c> (15 by
/// default) and on shutdown, and forgets rows older than <see cref="ApiRequestMetrics.KeepDays"/>
/// days once an hour. Counts that can't be written are dropped, with a log line.
/// </summary>
public sealed partial class ApiTrafficFlusher(ApiTrafficCounter counter, IServiceScopeFactory scopes, IClock clock, IConfiguration configuration, ILogger<ApiTrafficFlusher> logger)
    : BackgroundService
{
    // Never disposed: the host can dispose this service before its last flush at shutdown, and a
    // semaphore that never hands out its wait handle holds nothing to release.
#pragma warning disable CA2213
    private readonly SemaphoreSlim _gate = new(1, 1);
#pragma warning restore CA2213
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _pruned = new();

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach ((Guid tenantId, List<ApiRequestCount> counts) in counter.Take())
            {
                try
                {
                    await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                    scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenantId), TimeZoneInfo.Utc, Locale.Default);
                    ApiRequestMetrics metrics = scope.ServiceProvider.GetRequiredService<ApiRequestMetrics>();
                    await metrics.AddAsync(counts, cancellationToken).ConfigureAwait(false);
                    DateTimeOffset now = clock.UtcNow;
                    if (!_pruned.TryGetValue(tenantId, out DateTimeOffset last) || now - last > TimeSpan.FromHours(1))
                    {
                        await metrics.PruneAsync(cancellationToken).ConfigureAwait(false);
                        _pruned[tenantId] = now;
                    }
                }
#pragma warning disable CA1031 // A tenant's counts failing to write must not stop the others', nor the host.
                catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    LogFailed(logger, tenantId, counts.Sum(c => c.Count), ex.GetType().Name);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan every = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("PublicApi:FlushSeconds", 15), 1, 300));
        using PeriodicTimer timer = new(every);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await FlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down: StopAsync flushes what's left.
        }
    }

    [LoggerMessage(EventId = 4901, Level = LogLevel.Warning, Message = "Writing {Count} public API request counts failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, int count, string exception);
}

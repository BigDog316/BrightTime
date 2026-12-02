using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Contracts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Integrations.Traffic;

/// <summary>A client's traffic over a period: everything, what was refused (4xx but 429), what its limit held back, and when it was last seen.</summary>
public sealed record ApiClientTraffic(Guid? ClientId, long Requests, long Refused, long Throttled, long Failed, DateTimeOffset? LastSeen);

/// <summary>
/// The public API's request counts (D149, <c>integration.api_request_metric</c>): a row per
/// tenant, client, minute, route and status class, added to as the API host flushes what it has
/// counted. Kept for <see cref="KeepDays"/> days.
/// </summary>
public sealed class ApiRequestMetrics(IntegrationsDbContext db, ITenantContext tenant, IClock clock)
{
    public const int KeepDays = 30;

    public const int MaxEndpointLength = 200;

    /// <summary>Adds counts to the tenant's rows, making any that aren't there yet.</summary>
    public Task AddAsync(IReadOnlyList<ApiRequestCount> counts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(counts);
        if (counts.Count == 0)
        {
            return Task.CompletedTask;
        }

        Guid tenantId = tenant.TenantId.Value;
        Guid?[] clients = [.. counts.Select(c => c.ClientId)];
        DateTimeOffset[] minutes = [.. counts.Select(c => c.Minute.ToUniversalTime())];
        string[] endpoints = [.. counts.Select(c => c.Endpoint.Length > MaxEndpointLength ? c.Endpoint[..MaxEndpointLength] : c.Endpoint)];
        short[] classes = [.. counts.Select(c => c.StatusClass)];
        int[] numbers = [.. counts.Select(c => c.Count)];
        return db.InTransactionAsync(ct => db.Database.ExecuteSqlAsync(
            $"""
             insert into integration.api_request_metric (tenant_id, api_client_id, window_start, endpoint, status_class, request_count)
             select {tenantId}, c.client, date_trunc('minute', c.minute), c.endpoint, c.class, sum(c.n)
               from unnest({clients}::uuid[], {minutes}::timestamptz[], {endpoints}::text[], {classes}::smallint[], {numbers}::int[]) as c(client, minute, endpoint, class, n)
              group by c.client, date_trunc('minute', c.minute), c.endpoint, c.class
             on conflict (tenant_id, coalesce(api_client_id, '00000000-0000-0000-0000-000000000000'::uuid), window_start, endpoint, status_class)
             do update set request_count = api_request_metric.request_count + excluded.request_count
             """, ct), cancellationToken);
    }

    /// <summary>Forgets counts older than <see cref="KeepDays"/> days.</summary>
    public Task<int> PruneAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset before = clock.UtcNow.AddDays(-KeepDays);
        return db.InTransactionAsync(ct => db.Database.ExecuteSqlAsync($"delete from integration.api_request_metric where window_start < {before}", ct), cancellationToken);
    }

    /// <summary>Each client's traffic since a moment, anonymous traffic as the client none.</summary>
    public Task<IReadOnlyList<ApiClientTraffic>> SinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<ApiClientTraffic>>(async ct => await db.Database.SqlQuery<ApiClientTraffic>(
            $"""
             select api_client_id as "ClientId",
                    sum(request_count)::bigint as "Requests",
                    coalesce(sum(request_count) filter (where status_class = 4), 0)::bigint as "Refused",
                    coalesce(sum(request_count) filter (where status_class = 429), 0)::bigint as "Throttled",
                    coalesce(sum(request_count) filter (where status_class = 5), 0)::bigint as "Failed",
                    max(window_start) as "LastSeen"
               from integration.api_request_metric
              where window_start >= {since}
              group by api_client_id
             """).ToListAsync(ct).ConfigureAwait(false), cancellationToken);
}

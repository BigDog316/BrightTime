using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Modules.Identity.Rights;

/// <summary>What a replay found, record by record.</summary>
public sealed record ErasureReplayResult(IReadOnlyList<(ErasureRecord Record, ReplayedDeletion Outcome)> Records)
{
    public int Count(ReplayedDeletion outcome) => Records.Count(r => r.Outcome == outcome);
}

/// <summary>
/// After a restore (D173): every deletion in the erasure ledger that this database doesn't have
/// as completed is booked to be erased again, each in its own tenant, as the worker. The worker
/// then erases it as it did the first time. Safe to run at any time: a deletion the database
/// has completed is left alone.
/// </summary>
public static class ErasureReplay
{
    public static async Task<ErasureReplayResult> ReplayAsync(
        IServiceScopeFactory scopes, IReadOnlyList<ErasureRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(records);
        List<(ErasureRecord, ReplayedDeletion)> done = [];
        foreach (ErasureRecord record in records)
        {
            AsyncServiceScope scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(record.TenantId), TimeZoneInfo.Utc, Locale.Default);
                ReplayedDeletion outcome = await scope.ServiceProvider.GetRequiredService<SubjectRequests>()
                    .ReplayDeletionAsync(record.RequestId, new UserId(record.SubjectId), new UserId(record.RequestedBy), cancellationToken)
                    .ConfigureAwait(false);
                done.Add((record, outcome));
            }
        }

        return new ErasureReplayResult(done);
    }
}

using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Integrations.Districts;

/// <summary>Why a district's data was taken back (D161), as the audit records it.</summary>
public static class DistrictDataReasons
{
    /// <summary>The agreement ran out: the night's sweep switches the connection off and removes it all.</summary>
    public const string AgreementLapsed = "agreement_lapsed";

    /// <summary>An organiser asked for it to be removed.</summary>
    public const string Organiser = "organiser";

    /// <summary>The student hasn't been matched in <see cref="DistrictDataRetention.ForgetAfter"/>.</summary>
    public const string NotSeen = "not_seen";

    /// <summary>The agreement no longer allows the field.</summary>
    public const string FieldDropped = "field_dropped";
}

/// <summary>What a purge removed.</summary>
public sealed record DistrictPurge(int Restored, int Forgotten);

/// <summary>What the night's ageing removed.</summary>
public sealed record DistrictAgeing(int Restored, int Forgotten, int Runs);

/// <summary>
/// Keeping a district's data no longer than it's needed (D161, Education Law 2-d). Everything a
/// connection holds about students is the students it remembers (<c>external_identity_map</c>)
/// and the grades and schools it filled in (Enrollment's <c>roster_fact</c>). A purge takes all of
/// it back: the family's own value is put back wherever the district's is still there, and every
/// remembered student is forgotten. It happens when the agreement lapses, and when an organiser
/// asks. Each night, too, a student the sync hasn't matched for <see cref="ForgetAfter"/> is
/// forgotten the same way, a field the agreement no longer allows is taken back, and run records
/// older than <see cref="RunsKeptFor"/> are deleted. Runs only ever held counts.
/// </summary>
public sealed class DistrictDataRetention(IntegrationsDbContext db, IClock clock, IRosterMatching matching, AuditTrail audit)
{
    public const string Purged = "integration.district_data.purged";

    public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(30);

    public static readonly TimeSpan RunsKeptFor = TimeSpan.FromDays(365);

    /// <summary>Takes back everything <paramref name="connectionId"/> holds about students, audited.</summary>
    public async Task<DistrictPurge> PurgeAsync(Guid connectionId, string reason, Guid? actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        // The family's values first: if forgetting failed after, the next purge finds the rest.
        IReadOnlyList<Guid> restored = await matching.RestoreAsync(connectionId, null, null, reason, cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = clock.StoredNow();
        int forgotten = await db.InTransactionAsync(async ct =>
        {
            int gone = await db.Database.ExecuteSqlAsync(
                $"delete from integration.external_identity_map where connection_id = {connectionId}", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"update integration.district_connection set data_purged_at = {now} where id = {connectionId}", ct).ConfigureAwait(false);
            await audit.RecordInTransactionAsync(db, new AuditAccess
            {
                Action = Purged,
                ActorId = actor is { } by ? new UserId(by) : null,
                SubjectKind = "district_connection",
                SubjectIds = [connectionId],
                Detail = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["reason"] = reason,
                    ["restored"] = restored.Count.ToString(CultureInfo.InvariantCulture),
                    ["forgotten"] = gone.ToString(CultureInfo.InvariantCulture),
                },
            }, ct).ConfigureAwait(false);
            return gone;
        }, cancellationToken).ConfigureAwait(false);
        return new DistrictPurge(restored.Count, forgotten);
    }

    /// <summary>The night's ageing, for the current tenant: students not matched lately, fields no longer allowed, old runs.</summary>
    public async Task<DistrictAgeing> AgeAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        DateTimeOffset cutoff = now - ForgetAfter;
        List<ConnectionFields> connections = await db.InTransactionAsync(ct => db.Database.SqlQuery<ConnectionFields>(
                $"select id as \"Id\", data_elements as \"DataElements\" from integration.district_connection order by id")
            .ToListAsync(ct), cancellationToken).ConfigureAwait(false);

        int restored = 0, forgotten = 0;
        foreach (ConnectionFields c in connections)
        {
            Guid id = c.Id;

            // A young person stays remembered while any of the district's ids for them was matched lately.
            List<Guid> stale = await db.InTransactionAsync(ct => db.Database.SqlQuery<Guid>(
                    $"""
                     select internal_id as "Value" from integration.external_identity_map
                      where connection_id = {id} and entity_kind = 'student'
                      group by internal_id having max(last_seen_at) < {cutoff}
                     """)
                .ToListAsync(ct), cancellationToken).ConfigureAwait(false);
            if (stale.Count > 0)
            {
                restored += (await matching.RestoreAsync(id, stale, null, DistrictDataReasons.NotSeen, cancellationToken).ConfigureAwait(false)).Count;
                Guid[] ids = [.. stale];
                forgotten += await db.InTransactionAsync(ct => db.Database.ExecuteSqlAsync(
                        $"delete from integration.external_identity_map where connection_id = {id} and internal_id = any({ids})", ct),
                    cancellationToken).ConfigureAwait(false);
            }

            string[] dropped = [.. RosterFields.All.Where(f => !c.DataElements.Contains(f, StringComparer.Ordinal))];
            if (dropped.Length > 0)
            {
                restored += (await matching.RestoreAsync(id, null, dropped, DistrictDataReasons.FieldDropped, cancellationToken).ConfigureAwait(false)).Count;
            }
        }

        DateTimeOffset runsBefore = now - RunsKeptFor;
        int runs = await db.InTransactionAsync(ct => db.Database.ExecuteSqlAsync(
            $"delete from integration.roster_sync_run where started_at < {runsBefore}", ct), cancellationToken).ConfigureAwait(false);
        return new DistrictAgeing(restored, forgotten, runs);
    }

    /// <summary>Books an organiser's request to remove a connection's data; one already waiting absorbs it.</summary>
    public static Task<bool> BookPurgeAsync(BrightTimeDbContext db, TenantId tenant, Guid connectionId, Guid requestedBy, CancellationToken ct) =>
        db.EnqueueJobAsync(new JobRequest
        {
            JobType = DistrictPurgeHandler.JobType,
            TenantId = tenant,
            UniqueKey = $"{DistrictPurgeHandler.JobType}:{connectionId:N}",
            Payload = new DistrictPurgeHandler.Request(connectionId, requestedBy),
        }, ct);

    private sealed record ConnectionFields(Guid Id, string[] DataElements);
}

/// <summary>Removes a connection's data on the worker, as an organiser asked (D161).</summary>
public sealed class DistrictPurgeHandler(DistrictDataRetention retention) : IJobHandler
{
    public static string JobType => "integration.district_purge";

    /// <summary>Identifiers only.</summary>
    public sealed record Request(Guid ConnectionId, Guid RequestedBy);

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Request request = context.ReadPayload<Request>();
        await retention.PurgeAsync(request.ConnectionId, DistrictDataReasons.Organiser, request.RequestedBy, cancellationToken).ConfigureAwait(false);
    }
}

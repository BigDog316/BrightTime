using BrightTime.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BrightTime.Infrastructure.Jobs;

/// <summary>Enqueues work in the caller's own transaction.</summary>
public static class JobEnqueue
{
    /// <summary>
    /// Writes the job through <paramref name="db"/>'s connection and current transaction, so the
    /// job exists only if the change that caused it commits. Returns false when the request
    /// collapsed into a job with the same <see cref="JobRequest.UniqueKey"/> that has not started.
    /// </summary>
    /// <remarks>
    /// The application role may enqueue only for its own tenant: the RLS WITH CHECK on
    /// platform.job refuses any other. Must run inside a transaction; the context refuses otherwise.
    /// </remarks>
    public static async Task<bool> EnqueueJobAsync(
        this BrightTimeDbContext db,
        JobRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(request);

        Guid id = SharedKernel.Ids.UuidV7.NewId();
        Guid? tenant = request.TenantId?.Value;
        DateTimeOffset? runAfter = request.RunAfter;
        string payload = JobExecutionContext.WritePayload(request.Payload);

        int inserted = await db.Database.ExecuteSqlAsync(
            $"""
            insert into platform.job (id, tenant_id, queue, job_type, payload, priority, max_attempts, unique_key, run_after)
            values ({id}, {tenant}, {request.Queue}, {request.JobType}, {payload}::jsonb,
                    {request.Priority}, {request.MaxAttempts}, {request.UniqueKey}, coalesce({runAfter}, now()))
            on conflict (unique_key) where unique_key is not null and state = 'ready' do nothing
            """,
            cancellationToken).ConfigureAwait(false);

        return inserted == 1;
    }

    /// <summary>
    /// As the other overload, for work done on a plain connection: written in
    /// <paramref name="transaction"/>, whose tenant must already be set.
    /// </summary>
    public static async Task<bool> EnqueueJobAsync(
        this NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        JobRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(request);

        await using NpgsqlCommand command = new(
            """
            insert into platform.job (id, tenant_id, queue, job_type, payload, priority, max_attempts, unique_key, run_after)
            values (@id, @tenant, @queue, @type, @payload::jsonb, @priority, @attempts, @key, coalesce(@after, now()))
            on conflict (unique_key) where unique_key is not null and state = 'ready' do nothing
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("id", SharedKernel.Ids.UuidV7.NewId()));
        command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = request.TenantId is { } tenant ? tenant.Value : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("queue", request.Queue));
        command.Parameters.Add(new NpgsqlParameter("type", request.JobType));
        command.Parameters.Add(new NpgsqlParameter("payload", JobExecutionContext.WritePayload(request.Payload)));
        command.Parameters.Add(new NpgsqlParameter("priority", request.Priority));
        command.Parameters.Add(new NpgsqlParameter("attempts", request.MaxAttempts));
        command.Parameters.Add(new NpgsqlParameter("key", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)request.UniqueKey ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("after", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = request.RunAfter is { } after ? after : DBNull.Value });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }
}

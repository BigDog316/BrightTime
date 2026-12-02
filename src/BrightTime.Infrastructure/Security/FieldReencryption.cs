using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace BrightTime.Infrastructure.Security;

/// <summary>An encrypted column: <c>bytea</c>, named <c>*_enc</c>, holding <see cref="AesGcmFieldCipher"/> envelopes.</summary>
/// <param name="Schema">Its schema.</param>
/// <param name="Table">Its table.</param>
/// <param name="Column">The column.</param>
/// <param name="Rewritable">
/// Whether the pass can rewrite it: a plain table with a <c>uuid</c> primary key <c>id</c> and a
/// <c>tenant_id</c>. One that isn't is reported, never skipped quietly.
/// </param>
public sealed record EncryptedColumn(string Schema, string Table, string Column, bool Rewritable)
{
    /// <summary><c>schema.table.column</c>, as <c>platform.field_key_status</c> records it.</summary>
    public string Name => $"{Schema}.{Table}.{Column}";

    internal string QuotedTable => Quote(Schema) + "." + Quote(Table);

    internal string QuotedColumn => Quote(Column);

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}

/// <summary>How many values of one column are under one data-key version.</summary>
public sealed record KeyVersionCount(string Column, short KeyVersion, long Values);

/// <summary>What one run of the pass did.</summary>
/// <param name="Rewritten">Values moved onto the newest version.</param>
/// <param name="Failed">Values that couldn't be: unreadable, or a row the database refused to rewrite. Each is logged.</param>
/// <param name="StoppedAt">Where a run that ran out of time stopped; null when the pass finished.</param>
/// <param name="Counts">When it finished, what each column holds under each version.</param>
public sealed record ReencryptionRun(int Rewritten, int Failed, FieldReencryptionHandler.Progress? StoppedAt, IReadOnlyList<KeyVersionCount> Counts)
{
    public bool Finished => StoppedAt is null;
}

/// <summary>
/// The nightly re-encryption pass (D159), half past three in the county's time. Every encrypted
/// value written under an older data-key version is decrypted and written again under the newest,
/// so an old version can be retired once nothing is left under it. When the pass finishes it
/// records, in <c>platform.field_key_status</c>, how many values each column still has under each
/// version; that's what an operator reads before retiring one.
/// </summary>
/// <remarks>
/// <para>
/// The columns are found, not listed: every <c>bytea</c> column named <c>*_enc</c>. A new one is
/// covered without anyone remembering to add it; one on a table the pass can't rewrite is logged
/// as an error each night, and a test holds every one of them to the convention.
/// </para>
/// <para>
/// Each batch is its own transaction under the tenant's row-level security. A value is replaced
/// only if it's still the one read, so an edit made meanwhile wins and the newer write is already
/// under the newest key. <c>updated_at</c> isn't touched. A row the database refuses (a deferred
/// check that no longer holds for it) is retried alone, and if it's still refused it's logged and
/// left under its old version, which keeps that version from being retired.
/// </para>
/// <para>
/// A run stops after <see cref="Budget"/> and books its own continuation, because a job's lock
/// isn't renewed while it runs; the continuation picks up at the column and row it stopped at.
/// </para>
/// </remarks>
public sealed partial class FieldReencryptionHandler(
    NpgsqlDataSource dataSource, DerivedTenantDataKeyProvider keys, IFieldCipher cipher, IClock clock, ILogger<FieldReencryptionHandler> logger) : IJobHandler
{
    public static string JobType => "platform.reencrypt_fields";

    /// <summary>The time, in the county's zone, it runs each night.</summary>
    public static readonly TimeOnly At = new(3, 30);

    /// <summary>Rows read and rewritten in one transaction.</summary>
    public int BatchSize { get; init; } = 500;

    /// <summary>How long one run works before booking its continuation; well inside the job lock.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromMinutes(3);

    /// <summary>One waits per tenant at a time.</summary>
    public static string KeyFor(TenantId tenant) => $"{JobType}:{tenant.Value:N}";

    /// <summary>Where a run stopped: the column (<see cref="EncryptedColumn.Name"/>) and the last row id done in it.</summary>
    public sealed record Progress(string? Column, Guid? After);

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        TenantId tenant = context.TenantId ?? throw new InvalidOperationException($"{JobType} runs for one tenant.");
        ReencryptionRun run = await RunAsync(tenant, context.ReadPayload<Progress>(), Budget, cancellationToken).ConfigureAwait(false);
        LogRun(logger, tenant.Value, run.Rewritten, run.Failed, run.Finished);
        await BookAsync(tenant, run.StoppedAt, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Rewrites what's under an older version, from <paramref name="from"/> on, for up to
    /// <paramref name="budget"/> (at least one batch); without one, to the end. Finishing records
    /// the counts.
    /// </summary>
    public async Task<ReencryptionRun> RunAsync(TenantId tenant, Progress? from = null, TimeSpan? budget = null, CancellationToken cancellationToken = default)
    {
        long started = Stopwatch.GetTimestamp();
        short current = keys.CurrentVersion;
        IReadOnlyList<EncryptedColumn> columns = await FindColumnsAsync(dataSource, cancellationToken).ConfigureAwait(false);
        int start = from?.Column is { } name ? Math.Max(0, columns.ToList().FindIndex(c => c.Name == name)) : 0;
        int rewritten = 0, failed = 0;

        for (int i = start; i < columns.Count; i++)
        {
            EncryptedColumn column = columns[i];
            if (!column.Rewritable)
            {
                LogNotRewritable(logger, column.Name);
                continue;
            }

            Guid after = i == start && from?.Column == column.Name ? from.After ?? Guid.Empty : Guid.Empty;
            while (true)
            {
                Batch batch = await RewriteBatchAsync(tenant, column, current, after, cancellationToken).ConfigureAwait(false);
                rewritten += batch.Rewritten;
                failed += batch.Failed;
                if (batch.Read < BatchSize)
                {
                    break;
                }

                after = batch.Last;
                if (budget is { } limit && Stopwatch.GetElapsedTime(started) >= limit)
                {
                    return new ReencryptionRun(rewritten, failed, new Progress(column.Name, after), []);
                }
            }
        }

        IReadOnlyList<KeyVersionCount> counts = await RecordCountsAsync(tenant, columns, current, cancellationToken).ConfigureAwait(false);
        return new ReencryptionRun(rewritten, failed, null, counts);
    }

    private readonly record struct Batch(int Read, Guid Last, int Rewritten, int Failed);

    private readonly record struct Rewrite(Guid Id, byte[] Old, byte[] New);

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only identifiers read from pg_catalog are interpolated, each quoted; every value is a parameter.")]
    private async Task<Batch> RewriteBatchAsync(TenantId tenant, EncryptedColumn column, short current, Guid after, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        List<(Guid Id, byte[] Value)> rows = [];
        List<Rewrite> rewrites = [];
        int failed = 0;
        await using (NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await EnterAsync(connection, transaction, tenant, ct).ConfigureAwait(false);
            await using (NpgsqlCommand select = new(
                $"""
                select id, {column.QuotedColumn} from {column.QuotedTable}
                 where id > @after and {column.QuotedColumn} is not null and substring({column.QuotedColumn} from 2 for 2) <> @version
                 order by id limit @limit
                """, connection, transaction))
            {
                select.Parameters.Add(new NpgsqlParameter("after", NpgsqlDbType.Uuid) { Value = after });
                select.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Bytea) { Value = VersionBytes(current) });
                select.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = BatchSize });
                await using NpgsqlDataReader reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add((reader.GetGuid(0), await reader.GetFieldValueAsync<byte[]>(1, ct).ConfigureAwait(false)));
                }
            }

            foreach ((Guid id, byte[] value) in rows)
            {
                try
                {
                    string? plain = await cipher.DecryptAsync(tenant, value, ct).ConfigureAwait(false);
                    rewrites.Add(new Rewrite(id, value, (await cipher.EncryptAsync(tenant, plain, ct).ConfigureAwait(false))!));
                }
                catch (CryptographicException ex)
                {
                    failed++;
                    LogUnreadable(logger, column.Name, id, ex.Message);
                }
            }

            if (rewrites.Count == 0)
            {
                return new Batch(rows.Count, rows.Count > 0 ? rows[^1].Id : after, 0, failed);
            }

            try
            {
                await using NpgsqlBatch batch = new(connection, transaction);
                foreach (Rewrite rewrite in rewrites)
                {
                    batch.BatchCommands.Add(UpdateCommand(column, rewrite));
                }

                await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return new Batch(rows.Count, rows[^1].Id, rewrites.Count, failed);
            }
            catch (PostgresException)
            {
                // One row's refusal undid the batch; below, each is tried alone.
            }
        }

        int done = 0;
        foreach (Rewrite rewrite in rewrites)
        {
            try
            {
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
                await EnterAsync(connection, transaction, tenant, ct).ConfigureAwait(false);
                await using NpgsqlBatch one = new(connection, transaction);
                one.BatchCommands.Add(UpdateCommand(column, rewrite));
                await one.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                done++;
            }
            catch (PostgresException ex)
            {
                failed++;
                LogRefused(logger, column.Name, rewrite.Id, ex.SqlState);
            }
        }

        return new Batch(rows.Count, rows[^1].Id, done, failed);
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only identifiers read from pg_catalog are interpolated, each quoted; every value is a parameter.")]
    private static NpgsqlBatchCommand UpdateCommand(EncryptedColumn column, Rewrite rewrite)
    {
        // Only if it's still what was read: an edit made meanwhile is already under the newest key.
        NpgsqlBatchCommand command = new(
            $"update {column.QuotedTable} set {column.QuotedColumn} = @new where id = @id and {column.QuotedColumn} = @old");
        command.Parameters.Add(new NpgsqlParameter("new", NpgsqlDbType.Bytea) { Value = rewrite.New });
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = rewrite.Id });
        command.Parameters.Add(new NpgsqlParameter("old", NpgsqlDbType.Bytea) { Value = rewrite.Old });
        return command;
    }

    /// <summary>Counts each column's values by version and replaces the tenant's rows in <c>platform.field_key_status</c>.</summary>
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only identifiers read from pg_catalog are interpolated, each quoted; every value is a parameter.")]
    private async Task<IReadOnlyList<KeyVersionCount>> RecordCountsAsync(TenantId tenant, IReadOnlyList<EncryptedColumn> columns, short current, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await EnterAsync(connection, transaction, tenant, ct).ConfigureAwait(false);
        List<KeyVersionCount> counts = [];
        foreach (EncryptedColumn column in columns.Where(c => c.Rewritable))
        {
            // A value that can't carry a version (never written by the cipher) counts as version 0.
            await using NpgsqlCommand count = new(
                $"""
                select case when length({column.QuotedColumn}) >= 3 and get_byte({column.QuotedColumn}, 1) < 128
                            then (get_byte({column.QuotedColumn}, 1) << 8 | get_byte({column.QuotedColumn}, 2))::smallint
                            else 0::smallint end, count(*)
                  from {column.QuotedTable} where {column.QuotedColumn} is not null
                 group by 1 order by 1
                """, connection, transaction);
            await using NpgsqlDataReader reader = await count.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                counts.Add(new KeyVersionCount(column.Name, reader.GetInt16(0), reader.GetInt64(1)));
            }
        }

        await using NpgsqlBatch write = new(connection, transaction);
        NpgsqlBatchCommand clear = new("delete from platform.field_key_status where tenant_id = @tenant");
        clear.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = tenant.Value });
        write.BatchCommands.Add(clear);
        foreach (KeyVersionCount row in counts)
        {
            NpgsqlBatchCommand insert = new(
                """
                insert into platform.field_key_status (tenant_id, column_name, key_version, value_count, current_version, checked_at)
                values (@tenant, @column, @version, @count, @current, @at)
                """);
            insert.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = tenant.Value });
            insert.Parameters.Add(new NpgsqlParameter("column", NpgsqlDbType.Text) { Value = row.Column });
            insert.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Smallint) { Value = row.KeyVersion });
            insert.Parameters.Add(new NpgsqlParameter("count", NpgsqlDbType.Bigint) { Value = row.Values });
            insert.Parameters.Add(new NpgsqlParameter("current", NpgsqlDbType.Smallint) { Value = current });
            insert.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = clock.UtcNow });
            write.BatchCommands.Add(insert);
        }

        await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return counts;
    }

    /// <summary>Books the continuation now, or the next night's pass when <paramref name="stoppedAt"/> is null.</summary>
    private async Task BookAsync(TenantId tenant, Progress? stoppedAt, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await EnterAsync(connection, transaction, tenant, ct).ConfigureAwait(false);
        DateTimeOffset? runAfter = null;
        if (stoppedAt is null)
        {
            await using NpgsqlCommand zone = new("select timezone from platform.tenant where id = @tenant", connection, transaction);
            zone.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = tenant.Value });
            string? name = await zone.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            runAfter = NextRun(clock.UtcNow, name is not null && TimeZoneInfo.TryFindSystemTimeZoneById(name, out TimeZoneInfo? found) ? found : TimeZoneInfo.Utc);
        }

        await connection.EnqueueJobAsync(transaction, new JobRequest
        {
            JobType = JobType,
            TenantId = tenant,
            UniqueKey = KeyFor(tenant),
            Payload = stoppedAt,
            RunAfter = runAfter,
        }, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every encrypted column, in a fixed order, with whether the pass can rewrite it.</summary>
    public static async Task<IReadOnlyList<EncryptedColumn>> FindColumnsAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using NpgsqlCommand command = dataSource.CreateCommand(
            """
            select n.nspname, c.relname, a.attname,
                   c.relkind = 'r'
                   and exists (select 1 from pg_index x
                                 join pg_attribute k on k.attrelid = x.indrelid and k.attnum = x.indkey[0]
                                where x.indrelid = c.oid and x.indisprimary and x.indnkeyatts = 1
                                  and k.attname = 'id' and k.atttypid = 'uuid'::regtype)
                   and exists (select 1 from pg_attribute t
                                where t.attrelid = c.oid and t.attname = 'tenant_id' and t.atttypid = 'uuid'::regtype
                                  and t.attnum > 0 and not t.attisdropped)
              from pg_attribute a
              join pg_class c on c.oid = a.attrelid
              join pg_namespace n on n.oid = c.relnamespace
             where a.attname like '%\_enc' and a.atttypid = 'bytea'::regtype and a.attnum > 0 and not a.attisdropped
               and c.relkind in ('r', 'p') and not c.relispartition
               and n.nspname not in ('pg_catalog', 'information_schema') and n.nspname not like 'pg\_%'
             order by 1, 2, 3
            """);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        List<EncryptedColumn> columns = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(new EncryptedColumn(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3)));
        }

        return columns;
    }

    /// <summary>The next <see cref="At"/> in the county's zone after <paramref name="now"/>, in UTC.</summary>
    public static DateTimeOffset NextRun(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        DateTime local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        DateTime next = local.Date.Add(At.ToTimeSpan());
        if (next <= local)
        {
            next = next.AddDays(1);
        }

        while (zone.IsInvalidTime(next))
        {
            next = next.AddHours(1);
        }

        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUniversalTime();
    }

    private static byte[] VersionBytes(short version) => [(byte)(version >> 8), (byte)version];

    private static async Task EnterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TenantId tenant, CancellationToken ct)
    {
        await using NpgsqlCommand command = new(
            $"select set_config('{SessionVariables.TenantId}', @tenant, true), set_config('{SessionVariables.Reencrypting}', 'on', true)",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Text) { Value = tenant.Value.ToString() });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 5201, Level = LogLevel.Information, Message = "Re-encryption for tenant {Tenant}: {Rewritten} rewritten, {Failed} failed, finished {Finished}.")]
    private static partial void LogRun(ILogger logger, Guid tenant, int rewritten, int failed, bool finished);

    [LoggerMessage(EventId = 5202, Level = LogLevel.Error, Message = "Encrypted column {Column} can't be re-encrypted: it needs a plain table with a uuid primary key id and a tenant_id.")]
    private static partial void LogNotRewritable(ILogger logger, string column);

    [LoggerMessage(EventId = 5203, Level = LogLevel.Error, Message = "The value of {Column} in row {Id} can't be decrypted ({Reason}); it stays as it is.")]
    private static partial void LogUnreadable(ILogger logger, string column, Guid id, string reason);

    [LoggerMessage(EventId = 5204, Level = LogLevel.Warning, Message = "Re-encrypting {Column} in row {Id} was refused ({SqlState}); it stays under its old key.")]
    private static partial void LogRefused(ILogger logger, string column, Guid id, string sqlState);
}

/// <summary>
/// Books each tenant's pass when the worker starts, to run at once: the hosts restart to take up
/// a new data-key version, so that's when there's work. One already waiting absorbs the booking.
/// </summary>
public sealed partial class FieldReencryptionScheduler(NpgsqlDataSource dataSource, ILogger<FieldReencryptionScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (Guid tenant in await TenantsAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await BookAsync(dataSource, new TenantId(tenant), stoppingToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One tenant's failure must not stop the others'; the next start tries again.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogFailed(logger, tenant, ex.GetType().Name);
            }
        }
    }

    /// <summary>Books the tenant's pass to run now, unless one is already waiting.</summary>
    public static async Task<bool> BookAsync(NpgsqlDataSource dataSource, TenantId tenant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (NpgsqlCommand enter = new($"select set_config('{SessionVariables.TenantId}', @tenant, true)", connection, transaction))
        {
            enter.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Text) { Value = tenant.Value.ToString() });
            await enter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        bool booked = await connection.EnqueueJobAsync(transaction, new JobRequest
        {
            JobType = FieldReencryptionHandler.JobType,
            TenantId = tenant,
            UniqueKey = FieldReencryptionHandler.KeyFor(tenant),
        }, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return booked;
    }

    private async Task<List<Guid>> TenantsAsync(CancellationToken ct)
    {
        await using NpgsqlCommand command = dataSource.CreateCommand("select distinct tenant_id from platform.tenant_domain");
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        List<Guid> tenants = [];
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            tenants.Add(reader.GetGuid(0));
        }

        return tenants;
    }

    [LoggerMessage(EventId = 5205, Level = LogLevel.Error, Message = "Booking the re-encryption pass failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

/// <summary>Registration of the re-encryption pass, in the worker, after <see cref="FieldEncryption.AddFieldEncryption"/>.</summary>
public static class FieldReencryption
{
    public static IServiceCollection AddFieldReencryption(this IServiceCollection services)
    {
        services.AddJobHandler<FieldReencryptionHandler>();
        services.AddHostedService<FieldReencryptionScheduler>();
        return services;
    }
}

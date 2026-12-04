using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Migrate;

/// <summary>How a run behaves.</summary>
/// <param name="LockTimeout">
/// How long a migration waits for a lock on a table before it fails, so a migration queued
/// behind a long query doesn't stall every query queued behind it in turn.
/// </param>
/// <param name="AllowOtherUser">Run although the last migration here ran as another role.</param>
internal sealed record MigrationOptions(TimeSpan LockTimeout, bool AllowOtherUser = false)
{
    public static MigrationOptions Default { get; } = new(TimeSpan.FromSeconds(10));
}

/// <summary>A row of the journal: a migration that has run on this database.</summary>
internal sealed record AppliedMigration(int Version, string Name, string Checksum, string AppliedBy, DateTimeOffset AppliedAt);

/// <summary>What a database has run, and what this build would run next.</summary>
internal sealed record MigrationStatus(IReadOnlyList<AppliedMigration> Applied, IReadOnlyList<MigrationFile> Pending, string CurrentUser);

/// <summary>
/// Applies <c>db/migrations</c> to a database that holds data (D171). The schema files in
/// <c>db/schema</c> stay the source of truth; a test proves the migrations build the same
/// thing.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The journal is <c>brighttime_migration.applied</c>: each file's number, name, SHA-256,
/// role and time. The runner makes it, in a schema of its own, so it's never part of the
/// application's schema.</item>
/// <item>One run at a time, by a session advisory lock. A second run waits, then finds nothing
/// left to do, so every replica can run it on start.</item>
/// <item>Before anything runs, every row of the journal must match a file of the same name and
/// checksum. A changed file, or a migration this build doesn't have, stops the run.</item>
/// <item>Each file runs in its own transaction, on its own connection, with its journal row:
/// it all happens or none of it does. A file marked <c>-- migrate:no-transaction</c> runs
/// without one, and must be safe to run again.</item>
/// </list>
/// </remarks>
internal sealed class Migrator(string connectionString, MigrationOptions options, ILogger logger)
{
    /// <summary>The schema the journal lives in. Not part of the application's schema.</summary>
    public const string JournalSchema = "brighttime_migration";

    /// <summary>The advisory lock key: "BTMIGRAT" in ASCII.</summary>
    private const long LockKey = 0x4254_4D49_4752_4154;

    private const string CreateJournal = """
        create schema if not exists brighttime_migration;
        comment on schema brighttime_migration is
          'D171: the files in db/migrations that have run here. Written only by BrightTime.Migrate.';
        revoke all on schema brighttime_migration from public;
        create table if not exists brighttime_migration.applied (
          version    integer primary key check (version >= 0),
          name       text not null unique,
          checksum   text not null check (checksum ~ '^[0-9a-f]{64}$'),
          applied_by text not null default current_user,
          applied_at timestamptz not null default now(),
          took_ms    integer not null check (took_ms >= 0)
        );
        """;

    private readonly string _connection = new NpgsqlConnectionStringBuilder(connectionString)
    {
        // A pooled connection would go back to the pool still holding the lock.
        Pooling = false,
        ApplicationName = new NpgsqlConnectionStringBuilder(connectionString).ApplicationName ?? "brighttime-migrate",
    }.ConnectionString;

    /// <summary>What has run and what would run, without taking the lock or changing anything.</summary>
    public async Task<MigrationStatus> StatusAsync(IReadOnlyList<MigrationFile> files, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await OpenAsync(ct).ConfigureAwait(false);
        (IReadOnlyList<AppliedMigration> applied, string user) = await ReadJournalAsync(connection, ct).ConfigureAwait(false);
        return Check(files, applied, user, applying: false);
    }

    /// <summary>Applies every migration this database hasn't run, in order. Returns the ones it ran.</summary>
    public async Task<IReadOnlyList<MigrationFile>> MigrateAsync(IReadOnlyList<MigrationFile> files, CancellationToken ct)
    {
        await using NpgsqlConnection held = await OpenAsync(ct).ConfigureAwait(false);
        MigrateLog.Locking(logger);
        await ExecuteAsync(held, null, $"select pg_advisory_lock({LockKey})", ct).ConfigureAwait(false);

        (IReadOnlyList<AppliedMigration> applied, string user) = await ReadJournalAsync(held, ct).ConfigureAwait(false);
        MigrationStatus status = Check(files, applied, user, applying: true);
        if (status.Pending.Count == 0)
        {
            MigrateLog.UpToDate(logger, applied.Count);
            return [];
        }

        if (applied.Count == 0)
        {
            await ExecuteAsync(held, null, CreateJournal, ct).ConfigureAwait(false);
        }

        foreach (MigrationFile file in status.Pending)
        {
            await ApplyAsync(file, ct).ConfigureAwait(false);
        }

        // Closing the connection releases the lock.
        return status.Pending;
    }

    /// <summary>The journal's rows, refused unless they match the files; and what's left to run.</summary>
    internal MigrationStatus Check(IReadOnlyList<MigrationFile> files, IReadOnlyList<AppliedMigration> applied, string user, bool applying)
    {
        for (int i = 0; i < applied.Count; i++)
        {
            AppliedMigration row = applied[i];
            MigrationFile? file = files.FirstOrDefault(f => f.Version == row.Version);
            if (file is null)
            {
                throw new MigrationRefusedException(
                    $"This database has run {row.Name}, which this build doesn't have: a newer build migrated it. Run that build, or a later one.");
            }

            if (!string.Equals(file.Name, row.Name, StringComparison.Ordinal))
            {
                throw new MigrationRefusedException(
                    $"Migration {row.Version:D4} ran here as {row.Name}, but this build calls it {file.Name}. A migration that has run is never renamed.");
            }

            if (!string.Equals(file.Checksum, row.Checksum, StringComparison.Ordinal))
            {
                throw new MigrationRefusedException(
                    $"{row.Name} has changed since it ran here on {row.AppliedAt:yyyy-MM-dd}. Put the file back as it was and make the change in a new migration.");
            }

            if (row.Version != i)
            {
                throw new MigrationRefusedException($"The journal skips migration {i:D4}. Someone has edited brighttime_migration.applied.");
            }
        }

        if (applying && !options.AllowOtherUser && applied.Count > 0 && !string.Equals(applied[^1].AppliedBy, user, StringComparison.Ordinal))
        {
            throw new MigrationRefusedException(
                $"The last migration here ran as {applied[^1].AppliedBy}, and this run is {user}. Tables belong to the role that made them, so a " +
                "migration as another role can fail part-way through, or leave new tables owned by someone else. Run as " +
                $"{applied[^1].AppliedBy}, or pass --allow-other-user if the change is intended.");
        }

        return new MigrationStatus(applied, [.. files.Skip(applied.Count)], user);
    }

    private async Task ApplyAsync(MigrationFile file, CancellationToken ct)
    {
        MigrateLog.Applying(logger, file.Name);
        Stopwatch clock = Stopwatch.StartNew();

        // A connection of its own: whatever the file sets for its session ends with it.
        await using NpgsqlConnection connection = await OpenAsync(ct).ConfigureAwait(false);
        string lockTimeout = $"set {(file.InTransaction ? "local " : string.Empty)}lock_timeout = '{(long)options.LockTimeout.TotalMilliseconds}ms'";

        if (file.InTransaction)
        {
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, lockTimeout, ct).ConfigureAwait(false);
            await RunAsync(connection, transaction, file, ct).ConfigureAwait(false);
            await RecordAsync(connection, transaction, file, clock, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await ExecuteAsync(connection, null, lockTimeout, ct).ConfigureAwait(false);
            await RunAsync(connection, null, file, ct).ConfigureAwait(false);
            await RecordAsync(connection, null, file, clock, ct).ConfigureAwait(false);
        }

        MigrateLog.Applied(logger, file.Name, clock.ElapsedMilliseconds);
    }

    /// <summary>
    /// Runs a file's statements as one batch inside its transaction, or one at a time outside
    /// one, since each then commits as it goes.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The repository's own migration files.")]
    private async Task RunAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, MigrationFile file, CancellationToken ct)
    {
        IReadOnlyList<SqlStatement> statements = SqlStatements.Split(file.Sql);
        IEnumerable<IReadOnlyList<SqlStatement>> batches = file.InTransaction ? [statements] : statements.Select(s => (IReadOnlyList<SqlStatement>)[s]);
        foreach (IReadOnlyList<SqlStatement> part in batches.Where(b => b.Count > 0))
        {
            await using NpgsqlBatch batch = new(connection, transaction) { Timeout = 0 };
            foreach (SqlStatement statement in part)
            {
                batch.BatchCommands.Add(new NpgsqlBatchCommand(statement.Text));
            }

            try
            {
                await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (PostgresException ex)
            {
                // Npgsql gives each command that completed its type; the first without one failed.
                int index = ex.BatchCommand is { } failed ? batch.BatchCommands.IndexOf(failed) : -1;
                for (int i = 0; index < 0 && i < batch.BatchCommands.Count; i++)
                {
                    index = batch.BatchCommands[i].StatementType == StatementType.Unknown ? i : -1;
                }

                int? line = index < 0 ? null : LineOf(file.Sql, part[index], ex.Position);
                MigrateLog.Failed(logger, file.Name, line, ex.SqlState, ex.MessageText, ex.Detail, ex.Where);
                throw new MigrationFailedException(file.Name, line, ex);
            }
        }
    }

    /// <summary>
    /// The line of the file PostgreSQL pointed at: the position within the statement, or where
    /// the statement starts when there's none (an error inside a function body, say).
    /// </summary>
    internal static int LineOf(string sql, SqlStatement statement, int position)
    {
        int at = Math.Min(sql.Length, statement.Offset + Math.Max(0, position - 1));
        return 1 + sql.AsSpan(0, at).Count('\n');
    }

    private static async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, MigrationFile file, Stopwatch clock, CancellationToken ct)
    {
        // Back to the session's own role, in case the file set another, so the journal records
        // who ran it.
        await ExecuteAsync(connection, transaction, "reset role", ct).ConfigureAwait(false);
        await using NpgsqlCommand insert = new(
            "insert into brighttime_migration.applied (version, name, checksum, took_ms) values ($1, $2, $3, $4)", connection, transaction);
        insert.Parameters.Add(new() { Value = file.Version });
        insert.Parameters.Add(new() { Value = file.Name });
        insert.Parameters.Add(new() { Value = file.Checksum });
        insert.Parameters.Add(new() { Value = (int)Math.Min(int.MaxValue, clock.ElapsedMilliseconds) });
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(IReadOnlyList<AppliedMigration> Applied, string User)> ReadJournalAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using NpgsqlCommand who = new("select current_user::text, to_regclass('brighttime_migration.applied') is not null", connection);
        string user;
        bool exists;
        await using (NpgsqlDataReader reader = await who.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            user = reader.GetString(0);
            exists = reader.GetBoolean(1);
        }

        if (!exists)
        {
            return ([], user);
        }

        List<AppliedMigration> applied = [];
        await using NpgsqlCommand rows = new(
            "select version, name, checksum, applied_by, applied_at from brighttime_migration.applied order by version", connection);
        await using (NpgsqlDataReader reader = await rows.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                applied.Add(new AppliedMigration(
                    reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    await reader.GetFieldValueAsync<DateTimeOffset>(4, ct).ConfigureAwait(false)));
            }
        }

        return (applied, user);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        NpgsqlConnection connection = new(_connection);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The repository's own migration files and the runner's constant statements.")]
    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken ct)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

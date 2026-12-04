using BrightTime.Migrate;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// D171: <c>db/migrations</c> builds what <c>db/schema</c> builds, and the migrator keeps a
/// database's history honest.
/// </summary>
/// <remarks>
/// The databases here are the tests' own, dropped and rebuilt at the start of a run, not at the
/// end, so a failure leaves them behind to inspect: <c>brighttime_mig_files</c> from the schema
/// files, <c>brighttime_mig_steps</c> from the migrations, and <c>brighttime_mig_runner</c> for
/// the runner's rules, with small migrations of the tests' own.
/// </remarks>
[Collection(nameof(DatabaseCollection))]
public sealed class MigrationTests(DatabaseFixture database)
{
    private static readonly string Migrations = Path.Combine(DatabaseFixture.RepositoryRoot, "db", "migrations");
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Built? _built;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Built(string Files, string Migrated, SortedDictionary<string, string> FromFiles, SortedDictionary<string, string> FromMigrations);

    [Fact]
    public async Task The_migrations_build_what_db_schema_builds()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        Built built = await BuildBothAsync();

        IReadOnlyList<string> differences = SchemaCatalog.Compare(built.FromFiles, "db/schema", built.FromMigrations, "db/migrations");
        differences.ShouldBeEmpty(
            "db/migrations doesn't build what db/schema builds. Add a migration for the change (docs/technical/development.md):\n" +
            string.Join("\n", differences.Take(30)));

        // The comparison can't pass by reading nothing.
        string[] kinds =
        [
            "schema", "relation", "sequence", "column", "constraint", "index", "function", "trigger", "policy",
            "text search configuration", "statistics", "default privileges", "extension", "rows",
        ];
        foreach (string kind in kinds)
        {
            built.FromFiles.Keys.ShouldContain(k => k.StartsWith(kind + " ", StringComparison.Ordinal), $"no {kind} was read");
        }

        built.FromFiles.Count.ShouldBeGreaterThan(3000);
    }

    public static TheoryData<string, string> Changes() => new()
    {
        { "alter table platform.tenant add column mig_probe int", "column platform.tenant.mig_probe" },
        { "alter table platform.tenant alter column display_name set default 'probe'", "column platform.tenant.display_name" },
        { "alter table platform.tenant add constraint ck_mig_probe check (true)", "constraint platform.tenant.ck_mig_probe" },
        { "create index ix_mig_probe on platform.tenant (id)", "index platform.ix_mig_probe" },
        { "grant select on platform.tenant to brighttime_readonly", "relation platform.tenant" },
        { "alter table platform.tenant no force row level security", "relation platform.tenant" },
        { "create policy mig_probe on platform.tenant using (true)", "policy platform.tenant.mig_probe" },
        { "comment on function platform.queue_health() is 'probe'", "function platform.queue_health()" },
        { "create table platform.mig_probe (x int); insert into platform.mig_probe values (1)", "rows platform.mig_probe" },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task The_comparison_sees_a_change(string change, string key)
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        Built built = await BuildBothAsync();

        await using NpgsqlConnection connection = await Sql.OpenAsync(built.Migrated, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await Sql.ExecAsync(connection, transaction, change, []);
        SortedDictionary<string, string> changed = await SchemaCatalog.ReadAsync(connection, transaction, Ct);
        await transaction.RollbackAsync(Ct);

        IReadOnlyList<string> differences = SchemaCatalog.Compare(built.FromMigrations, "before", changed, "after");
        differences.ShouldContain(d => d.Contains(key, StringComparison.Ordinal), string.Join("\n", differences));
    }

    [Fact]
    public async Task Each_file_runs_once_in_order_and_is_recorded()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string db = await RecreateAsync("brighttime_mig_runner");
        using Folder folder = new();
        folder.Write("0000-make-t.sql", "create table t (x int);");
        folder.Write("0001-fill-t.sql", "insert into t values (1);");

        (await MigrateAsync(db, folder)).Select(f => f.Name).ShouldBe(["0000-make-t.sql", "0001-fill-t.sql"]);
        (await MigrateAsync(db, folder)).ShouldBeEmpty();

        folder.Write("0002-fill-t-again.sql", "insert into t values (2);");
        (await MigrateAsync(db, folder)).Select(f => f.Name).ShouldBe(["0002-fill-t-again.sql"]);

        (await ScalarAsync<long>(db, "select count(*) from t")).ShouldBe(2);
        IReadOnlyList<MigrationFile> files = MigrationFiles.Load(folder.Path);
        MigrationStatus status = await new Migrator(db, MigrationOptions.Default, NullLogger.Instance).StatusAsync(files, Ct);
        status.Pending.ShouldBeEmpty();
        status.Applied.Select(a => (a.Version, a.Name, a.Checksum)).ShouldBe(files.Select(f => (f.Version, f.Name, f.Checksum)));
        status.Applied.ShouldAllBe(a => a.AppliedBy == status.CurrentUser);
        (await ScalarAsync<bool>(db, "select has_schema_privilege('brighttime_app', 'brighttime_migration', 'usage')")).ShouldBeFalse();
    }

    [Fact]
    public async Task A_changed_file_stops_the_run_before_anything_runs_but_line_endings_are_not_a_change()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string db = await RecreateAsync("brighttime_mig_runner");
        using Folder folder = new();
        folder.Write("0000-make-t.sql", "create table t (x int);\ncreate table u (x int);\n");
        await MigrateAsync(db, folder);

        // A Windows checkout: CRLF and a byte-order mark. The same migration.
        folder.Write("0000-make-t.sql", "﻿create table t (x int);\r\ncreate table u (x int);\r\n");
        folder.Write("0001-fill-t.sql", "insert into t values (1);");
        (await MigrateAsync(db, folder)).Select(f => f.Name).ShouldBe(["0001-fill-t.sql"]);

        folder.Write("0000-make-t.sql", "create table t (x bigint);\ncreate table u (x int);\n");
        folder.Write("0002-fill-u.sql", "insert into u values (1);");
        MigrationRefusedException refused = await Should.ThrowAsync<MigrationRefusedException>(() => MigrateAsync(db, folder));
        refused.Message.ShouldContain("0000-make-t.sql has changed since it ran here");
        (await ScalarAsync<long>(db, "select count(*) from u")).ShouldBe(0, "nothing after the refusal ran");
    }

    [Fact]
    public async Task A_database_a_newer_build_migrated_is_refused()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string db = await RecreateAsync("brighttime_mig_runner");
        using Folder folder = new();
        folder.Write("0000-make-t.sql", "create table t (x int);");
        folder.Write("0001-fill-t.sql", "insert into t values (1);");
        await MigrateAsync(db, folder);

        folder.Delete("0001-fill-t.sql");
        MigrationRefusedException refused = await Should.ThrowAsync<MigrationRefusedException>(() => MigrateAsync(db, folder));
        refused.Message.ShouldContain("This database has run 0001-fill-t.sql, which this build doesn't have");

        folder.Write("0001-fill-it.sql", "insert into t values (1);");
        refused = await Should.ThrowAsync<MigrationRefusedException>(() => MigrateAsync(db, folder));
        refused.Message.ShouldContain("ran here as 0001-fill-t.sql, but this build calls it 0001-fill-it.sql");
    }

    [Fact]
    public async Task A_failed_migration_is_rolled_back_whole_and_names_its_line()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string db = await RecreateAsync("brighttime_mig_runner");
        using Folder folder = new();
        folder.Write("0000-make-t.sql", "create table t (x int);");
        folder.Write("0001-make-u.sql", "create table u (x int);\ninsert into u values (1);\n\nselect no_such_column\n  from u;\n");

        MigrationFailedException failed = await Should.ThrowAsync<MigrationFailedException>(() => MigrateAsync(db, folder));
        failed.Name.ShouldBe("0001-make-u.sql");
        failed.Line.ShouldBe(4);
        failed.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.UndefinedColumn);

        (await ScalarAsync<bool>(db, "select to_regclass('public.t') is not null")).ShouldBeTrue("the migration before it stays");
        (await ScalarAsync<bool>(db, "select to_regclass('public.u') is null")).ShouldBeTrue("its own work is undone");
        (await ScalarAsync<long>(db, "select count(*) from brighttime_migration.applied")).ShouldBe(1);

        folder.Write("0001-make-u.sql", "create table u (x int);\ninsert into u values (1);\n");
        (await MigrateAsync(db, folder)).Select(f => f.Name).ShouldBe(["0001-make-u.sql"]);
    }

    [Fact]
    public async Task A_file_marked_no_transaction_runs_outside_one()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string db = await RecreateAsync("brighttime_mig_runner");
        using Folder folder = new();
        folder.Write("0000-make-t.sql", "create table t (x int);");
        folder.Write("0001-index-t.sql", "-- migrate:no-transaction\ncreate index concurrently if not exists ix_t on t (x);\n");

        MigrationFiles.Load(folder.Path).Select(f => f.InTransaction).ShouldBe([true, false]);
        (await MigrateAsync(db, folder)).Count.ShouldBe(2);
        (await ScalarAsync<bool>(db, "select indisvalid from pg_index where indexrelid = 'ix_t'::regclass")).ShouldBeTrue();
    }

    [Fact]
    public async Task Two_runs_at_once_apply_each_file_once()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string db = await RecreateAsync("brighttime_mig_runner");
        using Folder folder = new();
        folder.Write("0000-make-t.sql", "create table t (x int);\nselect pg_sleep(1);\n");
        folder.Write("0001-fill-t.sql", "insert into t values (1);");

        IReadOnlyList<MigrationFile>[] runs = await Task.WhenAll(MigrateAsync(db, folder), MigrateAsync(db, folder));
        runs.Sum(r => r.Count).ShouldBe(2);
        runs.ShouldContain(r => r.Count == 0, "the second run waited for the first, then found nothing left");
        (await ScalarAsync<long>(db, "select count(*) from t")).ShouldBe(1);
    }

    [Fact]
    public async Task Another_role_than_the_last_one_is_refused_unless_allowed()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string db = await RecreateAsync("brighttime_mig_runner");
        using Folder folder = new();
        folder.Write("0000-make-t.sql", "create table t (x int);");
        await MigrateAsync(db, folder);
        await ScalarAsync<int>(db, """
            grant usage on schema brighttime_migration to brighttime_owner;
            grant select on brighttime_migration.applied to brighttime_owner;
            select 1
            """);

        folder.Write("0001-fill-t.sql", "insert into t values (1);");
        string asOwner = new NpgsqlConnectionStringBuilder(db) { Options = "-c role=brighttime_owner" }.ConnectionString;
        MigrationRefusedException refused = await Should.ThrowAsync<MigrationRefusedException>(() => MigrateAsync(asOwner, folder));
        refused.Message.ShouldContain("and this run is brighttime_owner");

        MigrationStatus status = await new Migrator(asOwner, MigrationOptions.Default, NullLogger.Instance)
            .StatusAsync(MigrationFiles.Load(folder.Path), Ct);
        status.Pending.Select(f => f.Name).ShouldBe(["0001-fill-t.sql"], "reading the status isn't refused");
        new Migrator(asOwner, MigrationOptions.Default with { AllowOtherUser = true }, NullLogger.Instance)
            .Check(MigrationFiles.Load(folder.Path), status.Applied, "brighttime_owner", applying: true)
            .Pending.Count.ShouldBe(1);
    }

    public static TheoryData<string[], string> BadFolders() => new()
    {
        { ["0000-a.sql", "0001_b.sql"], "0001_b.sql isn't named" },
        { ["0000-a.sql", "1-b.sql"], "1-b.sql isn't named" },
        { ["0000-a.sql", "0001-B.sql"], "0001-B.sql isn't named" },
        { ["0000-a.sql", "0001-b.sql", "0001-c.sql"], "0001-b.sql and 0001-c.sql have the same number" },
        { ["0000-a.sql", "0002-c.sql"], "Migration 0001 is missing" },
        { ["0001-b.sql"], "Migration 0000 is missing" },
        { [], "There are no migrations" },
        { ["0000-a.sql", "0001-b.sql", "0002-c.sql:select 'open"], "0002-c.sql: A quote opened at line 1 is never closed" },
    };

    [Theory]
    [MemberData(nameof(BadFolders))]
    public void A_folder_out_of_order_is_refused_before_connecting(string[] names, string message)
    {
        ArgumentNullException.ThrowIfNull(names);
        using Folder folder = new();
        foreach (string entry in names)
        {
            // name, or name:text
            string[] parts = entry.Split(':', 2);
            folder.Write(parts[0], parts.Length > 1 ? parts[1] : "select 1;");
        }

        folder.Write("README.txt", "not a migration");
        Should.Throw<MigrationRefusedException>(() => MigrationFiles.Load(folder.Path)).Message.ShouldContain(message);
    }

    public static TheoryData<string, string[]> Scripts() => new()
    {
        { "select 1; select 2;", ["select 1", "select 2"] },
        { "select 'a;b'; select 'it''s;'", ["select 'a;b'", "select 'it''s;'"] },
        { "select E'\\';'; select 2", ["select E'\\';'", "select 2"] },
        { "select \"a;b\" from t; select 2", ["select \"a;b\" from t", "select 2"] },
        { "do $$ begin perform 1; end $$; select 2", ["do $$ begin perform 1; end $$", "select 2"] },
        { "create function f() returns int language sql as $body$ select 1; $body$;", ["create function f() returns int language sql as $body$ select 1; $body$"] },
        { "select $1::int; select a$b from t", ["select $1::int", "select a$b from t"] },
        { "-- a; comment\nselect 1; /* one /* two; */ still; */ select 2;", ["-- a; comment\nselect 1", "/* one /* two; */ still; */ select 2"] },
        { "select 1;\n-- only a comment;\n", ["select 1"] },
        { "  \n", [] },
    };

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Statements_end_at_semicolons_outside_quotes_bodies_and_comments(string sql, string[] statements)
    {
        IReadOnlyList<SqlStatement> split = SqlStatements.Split(sql);
        split.Select(s => s.Text).ShouldBe(statements);
        split.ShouldAllBe(s => sql.Substring(s.Offset, s.Text.Length) == s.Text);
    }

    [Theory]
    [InlineData("select 'open", "A quote opened at line 1 is never closed")]
    [InlineData("do $x$ begin", "A body opened with $x$")]
    [InlineData("select 1 /* open", "A /* comment is never closed")]
    [InlineData("select 1;\ncreate function f() returns int language sql begin atomic select 1; end;", "line 2 has a begin atomic body")]
    public void A_script_the_runner_cannot_split_is_refused(string sql, string message) =>
        Should.Throw<MigrationRefusedException>(() => SqlStatements.Split(sql)).Message.ShouldContain(message);

    [Fact]
    public void The_repository_s_migrations_are_in_order_and_start_with_the_baseline()
    {
        IReadOnlyList<MigrationFile> files = MigrationFiles.Load(Migrations);
        files[0].Name.ShouldBe("0000-baseline.sql");
        files.ShouldAllBe(f => f.InTransaction || f.Version > 0);
    }

    private async Task<Built> BuildBothAsync()
    {
        await Gate.WaitAsync(Ct);
        try
        {
            if (_built is { } built)
            {
                return built;
            }

            string files = await RecreateAsync("brighttime_mig_files");
            await using (NpgsqlConnection connection = await Sql.OpenAsync(files, Ct))
            {
                string schema = Path.Combine(DatabaseFixture.RepositoryRoot, "db", "schema");
                foreach (string file in Directory.GetFiles(schema, "*.sql").Order(StringComparer.Ordinal))
                {
                    await Sql.ExecAsync(connection, null, await File.ReadAllTextAsync(file, Ct), []);
                }
            }

            string migrated = await RecreateAsync("brighttime_mig_steps");
            await new Migrator(migrated, MigrationOptions.Default, NullLogger.Instance).MigrateAsync(MigrationFiles.Load(Migrations), Ct);

            SortedDictionary<string, string> fromFiles;
            await using (NpgsqlConnection connection = await Sql.OpenAsync(files, Ct))
            {
                fromFiles = await SchemaCatalog.ReadAsync(connection, null, Ct);
            }

            SortedDictionary<string, string> fromMigrations;
            await using (NpgsqlConnection connection = await Sql.OpenAsync(migrated, Ct))
            {
                fromMigrations = await SchemaCatalog.ReadAsync(connection, null, Ct);
            }

            return (_built = new Built(files, migrated, fromFiles, fromMigrations));
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<string> RecreateAsync(string name)
    {
        await using (NpgsqlConnection admin = await Sql.OpenAsync(database.ConnectionString, Ct))
        {
            await Sql.ExecAsync(admin, null, $"drop database if exists {name} with (force)", []);
            await Sql.ExecAsync(admin, null, $"create database {name}", []);
        }

        return new NpgsqlConnectionStringBuilder(database.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
    }

    private static Task<IReadOnlyList<MigrationFile>> MigrateAsync(string connection, Folder folder) =>
        new Migrator(connection, MigrationOptions.Default, NullLogger.Instance).MigrateAsync(MigrationFiles.Load(folder.Path), Ct);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test literals.")]
    private static async Task<T> ScalarAsync<T>(string connection, string sql)
    {
        await using NpgsqlConnection open = await Sql.OpenAsync(connection, Ct);
        await using NpgsqlCommand command = new(sql, open);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>A temporary folder of migrations, deleted afterwards.</summary>
    private sealed class Folder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("brighttime-migrations-").FullName;

        public void Write(string name, string text) => File.WriteAllText(System.IO.Path.Combine(Path, name), text);

        public void Delete(string name) => File.Delete(System.IO.Path.Combine(Path, name));

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}

using BrightTime.Infrastructure.Auditing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// <c>platform.audit_event</c> as the database enforces it: append-only by grant and by trigger,
/// on the parent and on every partition, with partition upkeep reserved to the jobs role. One way
/// through (D164): the worker's pseudonymise_audit() replaces an erased person's id.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class AuditTableTests(DatabaseFixture database)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Cs => database.ConnectionString;

    private static string CurrentPartition => "audit_event_" + DateTime.UtcNow.ToString("yyyyMM", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task The_application_can_append_but_not_change_or_remove_a_row()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        Guid tenant = await TenantAsync("audit-app");

        long written = await Sql.AsAppAsync(Cs, tenant, null, async (c, t) =>
        {
            await InsertAsync(c, t, tenant);
            return await Sql.ScalarAsync<long>(c, t, "select count(*) from platform.audit_event", []);
        }, Ct);
        written.ShouldBe(1);

        foreach (string change in new[]
                 {
                     "update platform.audit_event set reason = 'edited'",
                     "delete from platform.audit_event",
                     $"delete from platform.{CurrentPartition}",
                     $"update platform.{CurrentPartition} set reason = 'edited'",
                     "delete from platform.audit_event_default",
                 })
        {
            PostgresException refused = await Should.ThrowAsync<PostgresException>(() =>
                Sql.AsAppAsync(Cs, tenant, null, async (c, t) =>
                {
                    await InsertAsync(c, t, tenant);
                    await Sql.ExecAsync(c, t, change, []);
                }, Ct));
            refused.SqlState.ShouldBe("42501", change);
        }
    }

    [Fact]
    public async Task Not_even_the_owner_can_change_a_row_by_way_of_a_partition()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        Guid tenant = await TenantAsync("audit-owner");

        foreach (string change in new[]
                 {
                     "update platform.audit_event set reason = 'edited' where tenant_id = @t",
                     $"update platform.{CurrentPartition} set reason = 'edited' where tenant_id = @t",
                     $"delete from platform.{CurrentPartition} where tenant_id = @t",
                     $"truncate platform.{CurrentPartition}",
                     "truncate platform.audit_event_default",
                 })
        {
            (await OwnerAttemptAsync(tenant, change)).MessageText.ShouldContain("append-only", Case.Sensitive, change);
        }
    }

    /// <summary>As the superuser, which owns everything and bypasses every grant: only the trigger stands in the way.</summary>
    private async Task<PostgresException> OwnerAttemptAsync(Guid tenant, string change)
    {
        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(Ct);
        await InsertAsync(connection, tx, tenant);
        return await Should.ThrowAsync<PostgresException>(() => Sql.ExecAsync(connection, tx, change, [("t", tenant)]));
    }

    [Fact]
    public async Task Every_partition_is_sealed_however_it_was_made()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);

        long unsealed = await Sql.ScalarAsync<long>(connection, null,
            """
            select count(*) from pg_inherits i join pg_class c on c.oid = i.inhrelid
            where i.inhparent = 'platform.audit_event'::regclass
              and (not exists (select 1 from pg_trigger t where t.tgrelid = c.oid and t.tgname = 'audit_partition_append_only')
                   or has_table_privilege('brighttime_app', c.oid, 'select,insert,update,delete')
                   or has_table_privilege('brighttime_jobs', c.oid, 'select,insert,update,delete'))
            """, []);
        unsealed.ShouldBe(0);
    }

    [Fact]
    public async Task Only_the_jobs_role_may_run_partition_upkeep()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        Guid tenant = await TenantAsync("audit-upkeep");

        foreach (string call in new[] { "select platform.ensure_audit_partitions(1)", "select platform.audit_default_partition_rows()", "select platform.seal_audit_partition('audit_event_default')" })
        {
            PostgresException refused = await Should.ThrowAsync<PostgresException>(() =>
                Sql.AsAppAsync(Cs, tenant, null, (c, t) => Sql.ExecAsync(c, t, call, []), Ct));
            refused.SqlState.ShouldBe("42501", call);
        }

        long stray = await Sql.AsRoleAsync(Cs, "brighttime_jobs", tenant, null, async (c, t) =>
        {
            await Sql.ExecAsync(c, t, "select platform.ensure_audit_partitions(6)", []);
            return await Sql.ScalarAsync<long>(c, t, "select platform.audit_default_partition_rows()", []);
        }, Ct);
        stray.ShouldBe(0);

        // Sealing is the owner's own step inside upkeep, not something the worker calls.
        PostgresException sealing = await Should.ThrowAsync<PostgresException>(() =>
            Sql.AsRoleAsync(Cs, "brighttime_jobs", tenant, null, async (c, t) =>
            {
                await Sql.ExecAsync(c, t, "select platform.seal_audit_partition('audit_event_default')", []);
                return true;
            }, Ct));
        sealing.SqlState.ShouldBe("42501");
    }

    [Fact]
    public async Task The_worker_creates_partitions_ahead_and_reports_stray_rows()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(Cs);
        using AuditPartitionMaintenance maintenance = new(source, NullLogger<AuditPartitionMaintenance>.Instance);

        (await maintenance.RunOnceAsync(Ct)).StrayRows.ShouldBe(0);

        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        string last = "audit_event_" + DateTime.UtcNow.AddMonths(AuditPartitionMaintenance.MonthsAhead - 1)
            .ToString("yyyyMM", System.Globalization.CultureInfo.InvariantCulture);
        (await Sql.ScalarAsync<long>(connection, null,
            "select count(*) from pg_class where relname = @n and relnamespace = 'platform'::regnamespace", [("n", last)]))
            .ShouldBe(1, $"{last} exists a quarter ahead");
    }

    [Fact]
    public async Task A_month_is_dropped_whole_once_past_every_tenants_audit_period()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        Guid tenant = await TenantAsync("audit-expiry");
        await using NpgsqlConnection owner = await Sql.OpenAsync(Cs, Ct);
        string[] months = ["201801", "202001"];
        try
        {
            // Two old months, made and sealed as the upkeep makes them, a row in each.
            foreach (string month in months)
            {
                DateTime from = DateTime.ParseExact(month, "yyyyMM", System.Globalization.CultureInfo.InvariantCulture);
                await Sql.ExecAsync(owner, null,
                    $"""
                     create table platform.audit_event_{month} partition of platform.audit_event
                       for values from ('{from:yyyy-MM-dd}') to ('{from.AddMonths(1):yyyy-MM-dd}');
                     alter table platform.audit_event_{month} enable row level security;
                     alter table platform.audit_event_{month} force row level security;
                     select platform.seal_audit_partition('audit_event_{month}');
                     """, []);
                await Sql.ExecAsync(owner, null,
                    "insert into platform.audit_event (id, tenant_id, occurred_at, actor_kind, action) values (@id, @t, @at, 'job', 'test.expiry')",
                    [("id", Guid.CreateVersion7()), ("t", tenant), ("at", new DateTimeOffset(from.AddDays(14), TimeSpan.Zero))]);
            }

            // As a role, in a transaction the helper rolls back: what it dropped.
            Task<string[]> ExpireAsync(string role) => Sql.AsRoleAsync(Cs, role, tenant, null, async (c, t) =>
            {
                List<string> dropped = [];
                await using NpgsqlCommand command = new("select platform.drop_expired_audit_partitions()", c, t);
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    dropped.Add(reader.GetString(0));
                }

                return dropped.ToArray();
            }, Ct);
            async Task SetAsync(string action, int days) => await Sql.ExecAsync(owner, null,
                "update platform.retention_policy set action = @a, retain_days = @d where tenant_id = @t and data_class = 'audit'",
                [("a", action), ("d", days), ("t", tenant)]);
            async Task<long> MonthsLeftAsync() => await Sql.ScalarAsync<long>(owner, null,
                "select count(*) from pg_class where relnamespace = 'platform'::regnamespace and relname = any(@n)",
                [("n", months.Select(m => "audit_event_" + m).ToArray())]);

            (await Should.ThrowAsync<PostgresException>(() => ExpireAsync("brighttime_app"))).SqlState.ShouldBe("42501");

            // One county keeping its audit another way keeps every month; so does one keeping it longer.
            await SetAsync("archive", 2557);
            (await ExpireAsync("brighttime_jobs")).ShouldBeEmpty();
            await SetAsync("delete", 3650);
            (await ExpireAsync("brighttime_jobs")).ShouldBeEmpty();
            (await MonthsLeftAsync()).ShouldBe(2);

            // Every county at seven years: January 2018 is past it, January 2020 isn't yet. The
            // worker's login may drop it; the daily upkeep does.
            await SetAsync("delete", 2557);
            (await ExpireAsync("brighttime_jobs")).ShouldBe(["audit_event_201801"]);
            await using NpgsqlDataSource source = NpgsqlDataSource.Create(Cs);
            using AuditPartitionMaintenance maintenance = new(source, NullLogger<AuditPartitionMaintenance>.Instance);
            (await maintenance.RunOnceAsync(Ct)).Dropped.ShouldBe(["audit_event_201801"]);
            (await MonthsLeftAsync()).ShouldBe(1);
            (await Sql.ScalarAsync<long>(owner, null, "select count(*) from platform.audit_event where tenant_id = @t", [("t", tenant)]))
                .ShouldBe(1, "January 2020's row stays");
            (await maintenance.RunOnceAsync(Ct)).Dropped.ShouldBeEmpty("nothing else is past it");
        }
        finally
        {
            foreach (string month in months)
            {
                await Sql.ExecAsync(owner, null, $"drop table if exists platform.audit_event_{month}", []);
            }
        }
    }

    [Fact]
    public async Task Only_the_worker_pseudonymises_a_person_and_only_in_its_tenant()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        Guid tenant = await TenantAsync("audit-erase");
        Guid elsewhere = await TenantAsync("audit-erase-other");
        Guid person = Guid.CreateVersion7();
        const string Named =
            """
            insert into platform.audit_event (id, tenant_id, actor_kind, actor_id, action, subject_ids, detail)
            values (@id, @t, 'user', @p, 'test.erase', array[@p, @o], jsonb_build_object('about', @p::text))
            """;
        Guid other = Guid.CreateVersion7();

        // The application can't call it, nor change a row with the setting turned on by hand.
        foreach (string attempt in new[]
                 {
                     "select platform.pseudonymise_audit(@p)",
                     "select set_config('brighttime.audit_pseudonymising', 'on', true); update platform.audit_event set actor_id = null where actor_id = @p",
                 })
        {
            PostgresException refused = await Should.ThrowAsync<PostgresException>(() =>
                Sql.AsAppAsync(Cs, tenant, null, async (c, t) =>
                {
                    await Sql.ExecAsync(c, t, Named, [("id", Guid.CreateVersion7()), ("t", tenant), ("p", person), ("o", other)]);
                    await Sql.ExecAsync(c, t, attempt, [("p", person)]);
                }, Ct));
            refused.SqlState.ShouldBe("42501", attempt);
        }

        // The worker can: every mention of the person in this tenant becomes one new id, nothing
        // else changes, and the way through closes behind it. All in one transaction, rolled back.
        const string Mentions =
            "select count(*) from platform.audit_event where tenant_id = @t and (actor_id = @p or @p = any(subject_ids) or strpos(detail::text, @p::text) > 0)";
        await Sql.AsRoleAsync(Cs, "brighttime_jobs", tenant, null, async (c, t) =>
        {
            await Sql.ExecAsync(c, t, "reset role", []);
            foreach (Guid where in new[] { tenant, tenant, elsewhere })
            {
                await Sql.ExecAsync(c, t, Named, [("id", Guid.CreateVersion7()), ("t", where), ("p", person), ("o", other)]);
            }

            await Sql.ExecAsync(c, t, "set local role brighttime_jobs", []);
            (await Sql.ScalarAsync<long>(c, t, "select platform.pseudonymise_audit(@p)", [("p", person)])).ShouldBe(2);
            (await Sql.ScalarAsync<string>(c, t, "select current_setting('brighttime.audit_pseudonymising', true)", [])).ShouldBe("off");
            await Should.ThrowAsync<PostgresException>(() => Sql.ExecAsync(c, t, "savepoint s; update platform.audit_event set actor_id = null where actor_id = @p", [("p", person)]));
            await Sql.ExecAsync(c, t, "rollback to savepoint s; reset role", []);

            (await Sql.ScalarAsync<long>(c, t, Mentions, [("t", tenant), ("p", person)])).ShouldBe(0);
            (await Sql.ScalarAsync<long>(c, t, Mentions, [("t", elsewhere), ("p", person)])).ShouldBe(1, "another tenant's log isn't this one's to change");
            (await Sql.ScalarAsync<long>(c, t,
                """
                select count(distinct actor_id) from platform.audit_event
                 where tenant_id = @t and action = 'test.erase' and actor_id = subject_ids[1] and @o = subject_ids[2] and detail->>'about' = actor_id::text
                """, [("t", tenant), ("o", other)])).ShouldBe(1, "the entries stay together under one new id, with everyone else as they were");
            return true;
        }, Ct);
    }

    private async Task<Guid> TenantAsync(string prefix)
    {
        Guid tenant = Guid.CreateVersion7();
        await using NpgsqlConnection seed = await Sql.OpenAsync(Cs, Ct);
        await Sql.SeedTenantAsync(seed, tenant, prefix + "-" + tenant.ToString("N"));
        return tenant;
    }

    private static Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenant) =>
        Sql.ExecAsync(connection, transaction,
            "insert into platform.audit_event (id, tenant_id, actor_kind, action) values (@id, @t, 'anonymous', 'test.append')",
            [("id", Guid.CreateVersion7()), ("t", tenant)]);
}

using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Retention;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Notifications.Retention;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.Modules.Opportunities.Retention;
using BrightTime.Modules.Platform.Persistence;
using BrightTime.Modules.Platform.Retention;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BrightTime.Api.Tests;

/// <summary>
/// Retention (Q4, D176): every tenant starts with Q4's periods; each night a tenant's search log
/// and deliveries past theirs are deleted on the jobs login, its own rows only, audited as counts,
/// and the next night booked; and once a day the worker forgets dispatched messages, finished jobs
/// and old ledger records, keeping what failed.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class RetentionApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    [Fact]
    public async Task Every_tenant_starts_with_Q4s_periods_however_it_is_made()
    {
        RequireDatabase();
        Guid other = await NewTenantAsync();
        foreach (Guid tenant in new[] { api.Data.TenantId, other })
        {
            string periods = await api.ScalarAsync<string>(
                "select string_agg(data_class || '=' || retain_days || ':' || action, ',' order by data_class) from platform.retention_policy where tenant_id = @t",
                ("t", tenant));
            periods.ShouldBe(
                "application=1096:delete,attendance=1096:delete,audit=2557:delete,community_post=731:delete,media=731:delete," +
                "message=731:delete,notification_delivery=90:delete,search_log=90:delete,survey_response=1827:delete");
        }

        (await api.ScalarAsync<string>("select legal_basis from platform.retention_policy where tenant_id = @t and data_class = 'attendance'", ("t", other)))
            .ShouldContain("2 CFR 200.334");
    }

    [Fact]
    public async Task A_tenants_sweep_deletes_its_own_rows_past_its_periods_and_books_the_next_night()
    {
        RequireDatabase();
        Guid kettle = api.Data.TenantId;
        Guid other = await NewTenantAsync();
        // The other county keeps deliveries a way that isn't built: its sweep leaves them.
        await api.ExecuteAsync("update platform.retention_policy set action = 'anonymise' where tenant_id = @t and data_class = 'notification_delivery'", ("t", other));
        string tag = ApiFixture.Letters();
        foreach (Guid tenant in new[] { kettle, other })
        {
            await SearchAsync(tenant, tag, daysAgo: 91);
            await SearchAsync(tenant, tag, daysAgo: 89);
            await DeliveryAsync(tenant, tag, daysAgo: 91);
            await DeliveryAsync(tenant, tag, daysAgo: 1);
        }

        IReadOnlyDictionary<string, long> swept = await SweepAsync(kettle);
        swept[DataClass.SearchLog].ShouldBe(1);
        swept[DataClass.NotificationDelivery].ShouldBe(1);
        (await SearchesAsync(kettle, tag)).ShouldBe(1, "the one from 89 days ago is kept");
        (await DeliveriesAsync(kettle, tag)).ShouldBe(1);
        (await SearchesAsync(other, tag)).ShouldBe(2, "another tenant's rows aren't Kettle's sweep's");
        (await DeliveriesAsync(other, tag)).ShouldBe(2);

        (await api.ScalarAsync<string>(
            "select (detail->>'search_log') || ',' || (detail->>'notification_delivery') from platform.audit_event where tenant_id = @t and action = @a order by occurred_at desc limit 1",
            ("t", kettle), ("a", RetentionSweepHandler.PrunedAction)))
            .ShouldBe("1,1");
        DateTime next = await api.ScalarAsync<DateTime>(
            "select run_after from platform.job where unique_key = @k and state = 'ready'", ("k", RetentionSweepHandler.KeyFor(new TenantId(kettle))));
        DateTime local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(next, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
        TimeOnly.FromDateTime(local).ShouldBe(RetentionSweepHandler.At);
        next.ShouldBeGreaterThan(DateTime.UtcNow);

        IReadOnlyDictionary<string, long> theirs = await SweepAsync(other);
        theirs[DataClass.SearchLog].ShouldBe(1);
        theirs.ContainsKey(DataClass.NotificationDelivery).ShouldBeFalse();
        (await DeliveriesAsync(other, tag)).ShouldBe(2, "anonymising isn't built, so nothing is done");

        // Run again, there's nothing more to delete, and nothing is audited.
        long audited = await api.ScalarAsync<long>("select count(*) from platform.audit_event where tenant_id = @t and action = @a",
            ("t", kettle), ("a", RetentionSweepHandler.PrunedAction));
        (await SweepAsync(kettle)).Values.ShouldAllBe(n => n == 0);
        (await api.ScalarAsync<long>("select count(*) from platform.audit_event where tenant_id = @t and action = @a",
            ("t", kettle), ("a", RetentionSweepHandler.PrunedAction))).ShouldBe(audited);
    }

    [Fact]
    public async Task The_worker_forgets_dispatched_messages_finished_jobs_and_old_ledger_records_and_keeps_what_failed()
    {
        RequireDatabase();
        string tag = "retention.test." + ApiFixture.Letters();
        Guid kettle = api.Data.TenantId;
        foreach ((int Days, bool Processed) message in new[] { (31, true), (29, true), (90, false) })
        {
            await api.ExecuteAsync(
                """
                insert into platform.outbox_message (message_id, tenant_id, occurred_at, source_module, message_type, payload, processed_at)
                values (gen_random_uuid(), @t, now() - make_interval(days => @d), 'test', @m, '{}',
                        case when @p then now() - make_interval(days => @d) end)
                """, ("t", kettle), ("d", message.Days), ("m", tag), ("p", message.Processed));
        }

        foreach ((int Days, string State) job in new[] { (31, "succeeded"), (31, "cancelled"), (31, "dead"), (29, "succeeded") })
        {
            await api.ExecuteAsync(
                """
                insert into platform.job (id, job_type, state, created_at, completed_at)
                values (gen_random_uuid(), @j, @s, now() - make_interval(days => @d), now() - make_interval(days => @d))
                """, ("j", tag), ("s", job.State), ("d", job.Days));
        }

        string folder = Directory.CreateTempSubdirectory("brighttime-ledger-").FullName;
        FolderErasureLedger ledger = new(folder, keepDays: 44);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await ledger.RecordAsync(new ErasureRecord(kettle, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now.AddDays(-45)), Ct);
        await ledger.RecordAsync(new ErasureRecord(kettle, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now.AddDays(-43)), Ct);

        await using NpgsqlDataSource jobs = NpgsqlDataSource.Create(api.JobsConnection);
        using PlatformRetention retention = new(jobs, ledger, PlatformRetentionOptions.Default, SystemClock.Instance, NullLogger<PlatformRetention>.Instance);
        PlatformPruned pruned = await retention.RunOnceAsync(Ct);
        pruned.OutboxMessages.ShouldBeGreaterThanOrEqualTo(1);
        pruned.Jobs.ShouldBeGreaterThanOrEqualTo(2);
        pruned.LedgerRecords.ShouldBe(1);

        (await api.ScalarAsync<string>(
            "select string_agg(case when processed_at is null then 'pending' else 'dispatched' end, ',' order by occurred_at) from platform.outbox_message where message_type = @m",
            ("m", tag))).ShouldBe("pending,dispatched", "the one never dispatched is kept, however old");
        (await api.ScalarAsync<string>(
            "select string_agg(state || ':' || extract(day from now() - completed_at)::int, ',' order by state) from platform.job where job_type = @j",
            ("j", tag))).ShouldBe("dead:31,succeeded:29", "a dead job is kept for someone to look at");
        FolderErasureLedger.Read(folder).Single().CompletedAt.ShouldBe(now.AddDays(-43), TimeSpan.FromSeconds(1));
    }

    private async Task<Guid> NewTenantAsync()
    {
        Guid id = UuidV7.NewId();
        await api.ExecuteAsync(
            """
            insert into platform.tenant (id, slug, display_name, region_name, region_kind, default_locale, timezone, status, student_privacy_pack,
                                         privacy_contact_email, data_location)
            values (@i, @s, 'Retention County', 'Retention County', 'county', 'en', 'America/Chicago', 'active', 'ny-ed-law-2d',
                    'privacy@retention.example.org', 'the United States')
            """, ("i", id), ("s", "retention-" + ApiFixture.Letters()));
        return id;
    }

    private Task SearchAsync(Guid tenant, string tag, int daysAgo) => api.ExecuteAsync(
        "insert into opportunity.search_event (tenant_id, occurred_at, result_count, locale) values (@t, now() - make_interval(days => @d), 3, @g)",
        ("t", tenant), ("d", daysAgo), ("g", tag));

    private Task DeliveryAsync(Guid tenant, string tag, int daysAgo) => api.ExecuteAsync(
        """
        insert into notify.delivery (id, tenant_id, channel, template_key, address_hash, provider, queued_at)
        values (gen_random_uuid(), @t, 'email', @g, '\x00'::bytea, 'test', now() - make_interval(days => @d))
        """, ("t", tenant), ("d", daysAgo), ("g", tag));

    private Task<long> SearchesAsync(Guid tenant, string tag) =>
        api.ScalarAsync<long>("select count(*) from opportunity.search_event where tenant_id = @t and locale = @g", ("t", tenant), ("g", tag));

    private Task<long> DeliveriesAsync(Guid tenant, string tag) =>
        api.ScalarAsync<long>("select count(*) from notify.delivery where tenant_id = @t and template_key = @g", ("t", tenant), ("g", tag));

    /// <summary>The tenant's sweep as the worker runs it: on the jobs login, with the worker's pruners.</summary>
    private async Task<IReadOnlyDictionary<string, long>> SweepAsync(Guid tenant)
    {
        string jobs = api.JobsConnection;
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IClock>(SystemClock.Instance);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddBrightTimeDbContext<PlatformDbContext>(jobs, PlatformDbContext.SchemaName, PlatformDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<OpportunitiesDbContext>(jobs, OpportunitiesDbContext.SchemaName, OpportunitiesDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<NotificationsDbContext>(jobs, NotificationsDbContext.SchemaName, NotificationsDbContext.MigrationsHistoryTable);
        services.AddScoped(sp => new AuditTrail(sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>()));
        services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
        services.AddRetentionPruner<SearchLogPruner>();
        services.AddRetentionPruner<DeliveryPruner>();
        services.AddScoped<RetentionSweepHandler>();

        await using ServiceProvider worker = services.BuildServiceProvider();
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
        return await scope.ServiceProvider.GetRequiredService<RetentionSweepHandler>().SweepAsync(bookNext: true, Ct);
    }
}

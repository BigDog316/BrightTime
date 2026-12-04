using BrightTime.Abstractions.Security;
using BrightTime.Abstractions.Storage;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Media;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Retention;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Attendance.Persistence;
using BrightTime.Modules.Attendance.Records;
using BrightTime.Modules.Community.Persistence;
using BrightTime.Modules.Community.Retention;
using BrightTime.Modules.Learning.Portfolio;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Notifications.Retention;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.Modules.Opportunities.Retention;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Platform.Media;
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
/// Retention (Q4, D176 to D178): every tenant starts with Q4's periods; each night a tenant's search log
/// and deliveries past theirs are deleted on the jobs login, its own rows only, audited as counts,
/// and the next night booked; once a day the worker forgets dispatched messages, finished jobs and
/// old ledger records, keeping what failed; threads and conversations go whole unless reported;
/// and an enrolment's attendance goes whole, its participation kept.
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

    [Fact]
    public async Task Threads_and_conversations_go_whole_once_their_newest_is_past_two_years_unless_a_report_is_open()
    {
        RequireDatabase();
        Guid t = api.Data.TenantId;
        Guid org = await api.ScalarAsync<Guid>("select id from directory.organisation where tenant_id = @t order by id limit 1", ("t", t));
        Guid user = await api.ScalarAsync<Guid>("select id from identity.app_user where tenant_id = @t order by id limit 1", ("t", t));
        Guid space = Guid.CreateVersion7();
        await api.ExecuteAsync(
            "insert into community.space (id, tenant_id, org_id, space_kind, name, created_at) values (@s, @t, @o, 'interest_club', 'Retention club', now() - interval '900 days')",
            ("s", space), ("t", t), ("o", org));

        async Task<Guid> PostAsync(int daysAgo, Guid? replyTo = null)
        {
            Guid id = Guid.CreateVersion7();
            await api.ExecuteAsync(
                """
                insert into community.post (id, tenant_id, space_id, author_user_id, author_is_minor, body, state, published_at, created_at, reply_to_id)
                values (@i, @t, @s, @u, false, 'A post', 'published', now() - make_interval(days => @d), now() - make_interval(days => @d), @r)
                """, ("i", id), ("t", t), ("s", space), ("u", user), ("d", daysAgo), ("r", replyTo is { } r ? r : DBNull.Value));
            return id;
        }

        async Task<Guid> ConversationAsync(params int[] messagesDaysAgo)
        {
            Guid id = Guid.CreateVersion7();
            await api.ExecuteAsync(
                "insert into community.conversation (id, tenant_id, org_id, conversation_kind, created_at) values (@i, @t, @o, 'staff_internal', now() - interval '800 days')",
                ("i", id), ("t", t), ("o", org));
            foreach (int days in messagesDaysAgo)
            {
                await api.ExecuteAsync(
                    """
                    insert into community.message (id, tenant_id, conversation_id, sender_user_id, body, state, sent_at)
                    values (gen_random_uuid(), @t, @c, @u, 'A message', 'sent', now() - make_interval(days => @d))
                    """, ("t", t), ("c", id), ("u", user), ("d", days));
            }

            return id;
        }

        async Task<Guid> PictureAsync()
        {
            Guid id = Guid.CreateVersion7();
            await api.ExecuteAsync(
                "insert into platform.media_object (id, tenant_id, object_key, content_type, byte_size, sha256) values (@i, @t, @k, 'image/png', 1, '\\x00')",
                ("i", id), ("t", t), ("k", "retention/" + id.ToString("N")));
            return id;
        }

        Task ReportAsync(string kind, Guid target, string state) => api.ExecuteAsync(
            """
            insert into community.report (id, tenant_id, target_kind, target_id, reason_code, state, resolved_at)
            values (gen_random_uuid(), @t, @k, @g, 'harassment', @s, case when @s in ('actioned', 'dismissed') then now() end)
            """, ("t", t), ("k", kind), ("g", target), ("s", state));

        // A thread wholly past its two years goes, with its picture and screening; one with a newer
        // reply, one reported, and a recent one stay. A picture a recent post uses stays.
        Guid old = await PostAsync(800);
        Guid oldReply = await PostAsync(790, old);
        Guid revived = await PostAsync(800);
        await PostAsync(10, revived);
        Guid reported = await PostAsync(800);
        Guid reportedReply = await PostAsync(790, reported);
        await ReportAsync("post", reportedReply, "triaged");
        Guid recent = await PostAsync(5);
        Guid alone = await PictureAsync();
        Guid shared = await PictureAsync();
        await api.ExecuteAsync(
            "insert into community.post_media (post_id, media_id, alt_text) values (@a, @p, 'A drawing'), (@b, @q, 'A photo'), (@c, @q, 'A photo')",
            ("a", old), ("p", alone), ("b", oldReply), ("q", shared), ("c", recent));
        await api.ExecuteAsync(
            "insert into community.screening_result (id, tenant_id, target_kind, target_id, provider, decision) values (gen_random_uuid(), @t, 'post', @p, 'local', 'pass')",
            ("t", t), ("p", old));

        Guid quiet = await ConversationAsync(790, 780);
        Guid active = await ConversationAsync(790, 5);
        Guid escalated = await ConversationAsync(790);
        Guid empty = await ConversationAsync();
        await ReportAsync("message", await api.ScalarAsync<Guid>("select id from community.message where conversation_id = @c", ("c", escalated)), "escalated");

        IReadOnlyDictionary<string, long> swept = await SweepAsync(t);
        swept[DataClass.CommunityPost].ShouldBe(2);
        swept[DataClass.Message].ShouldBe(2);
        (await PostsAsync(space)).ShouldBe(5, "the revived and reported threads, two posts each, and the recent one stay");
        (await api.ScalarAsync<long>("select count(*) from community.post where id in (@a, @b)", ("a", old), ("b", oldReply))).ShouldBe(0);
        (await api.ScalarAsync<long>("select count(*) from community.screening_result where target_id = @p", ("p", old))).ShouldBe(0);
        (await api.ScalarAsync<long>("select count(*) from platform.media_object where id = @a", ("a", alone))).ShouldBe(0, "its only post went");
        (await api.ScalarAsync<long>("select count(*) from platform.media_object where id = @a", ("a", shared))).ShouldBe(1, "a recent post still shows it");
        (await api.ScalarAsync<string>("select actor_kind from platform.audit_event where action = 'media.removed' and @a = any(subject_ids)", ("a", alone)))
            .ShouldBe("job");
        (await ConversationsAsync(quiet, active, escalated, empty)).ShouldBe([active, escalated]);
        (await api.ScalarAsync<long>("select count(*) from community.message where conversation_id = @c", ("c", quiet))).ShouldBe(0);

        // The report closed, the next night's sweep takes the thread.
        await api.ExecuteAsync("update community.report set state = 'dismissed', resolved_at = now() where target_id = @r", ("r", reportedReply));
        (await SweepAsync(t))[DataClass.CommunityPost].ShouldBe(2);
        (await PostsAsync(space)).ShouldBe(3);
        (await api.ScalarAsync<long>("select count(*) from community.report where target_id = @r", ("r", reportedReply))).ShouldBe(1, "the report stays as the record");
    }

    [Fact]
    public async Task An_enrolments_attendance_goes_whole_once_its_last_meeting_is_past_three_years_and_its_hours_stay()
    {
        RequireDatabase();
        Guid t = api.Data.TenantId;
        Guid[] seeded = [.. (await api.ScalarAsync<string>(
            "select listing_id || ',' || family_member_id || ',' || org_id from enrollment.enrollment where tenant_id = @t order by id limit 1", ("t", t)))
            .Split(',').Select(Guid.Parse)];
        (Guid listing, Guid member, Guid org) = (seeded[0], seeded[1], seeded[2]);
        Guid[] users = [.. (await api.ScalarAsync<string>(
            "select string_agg(id::text, ',' order by id) from (select id from identity.app_user where tenant_id = @t order by id limit 2) u", ("t", t)))
            .Split(',').Select(Guid.Parse)];
        (Guid youth, Guid grownUp) = (users[0], users[1]);

        async Task<Guid> EnrolmentAsync()
        {
            Guid id = Guid.CreateVersion7();
            await api.ExecuteAsync(
                """
                insert into enrollment.enrollment (id, tenant_id, listing_id, family_member_id, youth_user_id, org_id, status, enrolled_at, ended_at)
                values (@i, @t, @l, @m, @y, @o, 'completed', now() - interval '1300 days', now() - interval '1100 days')
                """, ("i", id), ("t", t), ("l", listing), ("m", member), ("y", youth), ("o", org));
            return id;
        }

        async Task<Guid> RecordAsync(Guid enrolment, int daysAgo, Guid? supersededBy = null)
        {
            Guid id = Guid.CreateVersion7();
            await api.ExecuteAsync(
                """
                insert into attendance.attendance_record (id, tenant_id, org_id, listing_id, enrollment_id, occurrence_starts_at, state, minutes_attended, note_enc, superseded_by)
                values (@i, @t, @o, @l, @e, date_trunc('day', now()) - make_interval(days => @d), 'present', 60, '\x01'::bytea, @s)
                """, ("i", id), ("t", t), ("o", org), ("l", listing), ("e", enrolment), ("d", daysAgo), ("s", supersededBy is { } s ? s : DBNull.Value));
            return id;
        }

        // Two meetings over three years ago, one corrected; and an enrolment whose last meeting was a
        // month ago, which keeps its old one too.
        Guid old = await EnrolmentAsync();
        Guid correction = await RecordAsync(old, 1200);
        await RecordAsync(old, 1200, supersededBy: correction);
        await RecordAsync(old, 1150);
        Guid current = await EnrolmentAsync();
        await RecordAsync(current, 1200);
        await RecordAsync(current, 30);
        await api.ExecuteAsync(
            """
            insert into learning.participation_record (id, tenant_id, user_id, listing_id, enrollment_id, org_id, title_snapshot, started_on, sessions_attended, hours, source)
            values (gen_random_uuid(), @t, @u, @l, @e, @o, 'Robotics', current_date - 1200, 2, 2.00, 'attendance')
            """, ("t", t), ("u", youth), ("l", listing), ("e", old), ("o", org));
        string device = "retention-" + ApiFixture.Letters();
        foreach (int days in new[] { 1100, 10 })
        {
            await api.ExecuteAsync(
                "insert into attendance.attendance_sync_batch (id, tenant_id, device_id, received_at) values (gen_random_uuid(), @t, @d, now() - make_interval(days => @n))",
                ("t", t), ("d", device), ("n", days));
        }

        // Another county's sweep doesn't reach Kettle's attendance.
        (await SweepAsync(await NewTenantAsync()))[DataClass.Attendance].ShouldBe(0);
        (await RecordsAsync(old)).ShouldBe(3);

        (await SweepAsync(t))[DataClass.Attendance].ShouldBe(3, "both of the old enrolment's meetings and the corrected version");
        (await RecordsAsync(old)).ShouldBe(0);
        (await RecordsAsync(current)).ShouldBe(2, "its last meeting was a month ago");
        (await api.ScalarAsync<string>("select tenant_id || ':' || records from attendance.pruned_enrollment where enrollment_id = @e", ("e", old)))
            .ShouldBe($"{t}:3");
        (await api.ScalarAsync<long>("select count(*) from attendance.pruned_enrollment where enrollment_id = @e", ("e", current))).ShouldBe(0);
        (await api.ScalarAsync<long>("select count(*) from attendance.attendance_sync_batch where device_id = @d", ("d", device))).ShouldBe(1);

        // The learner's participation outlives its attendance, and follows the enrolment to another account.
        await PortfolioApiTests.LearningWorkerAsync(api, sp => sp.GetRequiredService<ParticipationProjector>().ProjectAsync(old, Ct));
        (await ParticipationAsync(old)).ShouldBe($"{youth}:2:2.00");
        await api.ExecuteAsync("update enrollment.enrollment set youth_user_id = @u where id = @e", ("u", grownUp), ("e", old));
        await PortfolioApiTests.LearningWorkerAsync(api, sp => sp.GetRequiredService<ParticipationProjector>().ProjectAsync(old, Ct));
        (await ParticipationAsync(old)).ShouldBe($"{grownUp}:2:2.00");

        (await SweepAsync(t))[DataClass.Attendance].ShouldBe(0);
    }

    private Task<long> RecordsAsync(Guid enrolment) =>
        api.ScalarAsync<long>("select count(*) from attendance.attendance_record where enrollment_id = @e", ("e", enrolment));

    private Task<string> ParticipationAsync(Guid enrolment) =>
        api.ScalarAsync<string>("select user_id || ':' || sessions_attended || ':' || hours from learning.participation_record where enrollment_id = @e", ("e", enrolment));

    private Task<long> PostsAsync(Guid space) =>
        api.ScalarAsync<long>("select count(*) from community.post where space_id = @s", ("s", space));

    private async Task<Guid[]> ConversationsAsync(params Guid[] ids)
    {
        string left = await api.ScalarAsync<string>(
            "select coalesce(string_agg(id::text, ','), '') from community.conversation where id = any(@i)", ("i", ids));
        return [.. ids.Where(i => left.Contains(i.ToString(), StringComparison.Ordinal))];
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
        services.AddBrightTimeDbContext<CommunityDbContext>(jobs, CommunityDbContext.SchemaName, CommunityDbContext.MigrationsHistoryTable);
        services.AddSingleton<IVirusScanner, TestPatternScanner>();
        services.AddScoped<IObjectStore, DatabaseObjectStore>();
        services.AddScoped<IMediaLibrary, MediaLibrary>();
        services.AddRetentionPruner<PostPruner>();
        services.AddRetentionPruner<MessagePruner>();
        services.AddBrightTimeDbContext<AttendanceDbContext>(jobs, AttendanceDbContext.SchemaName, AttendanceDbContext.MigrationsHistoryTable);
        services.AddRetentionPruner<AttendancePruner>();
        services.AddScoped<RetentionSweepHandler>();

        await using ServiceProvider worker = services.BuildServiceProvider();
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        TenantContext context = scope.ServiceProvider.GetRequiredService<TenantContext>();
        context.SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
        context.SetActor(UserId.None, ActorKind.Job);
        return await scope.ServiceProvider.GetRequiredService<RetentionSweepHandler>().SweepAsync(bookNext: true, Ct);
    }
}

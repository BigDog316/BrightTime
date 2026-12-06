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
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Enrollment.Retention;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.Modules.Landscape.Retention;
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
/// Retention (Q4, D176 to D181): every tenant starts with Q4's periods; each night a tenant's search log
/// and deliveries past theirs are deleted on the jobs login, its own rows only, audited as counts,
/// and the next night booked; once a day the worker forgets dispatched messages, finished jobs and
/// old ledger records, keeping what failed; threads and conversations go whole unless reported;
/// an enrolment's attendance goes whole, its participation kept; and applications go from their
/// last change, held while open or enrolled, a signed one emptied instead; and a survey's
/// responses go together once it's over; and media goes, with its bytes, two years after nothing
/// pointed at it.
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
                "application=1096:delete,attendance=1096:delete,audit=2557:delete,community_post=731:delete,daily_email_item=7:delete,household=1096:delete,media=731:delete," +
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
        string stale = "zzstale" + tag.ToLowerInvariant();
        foreach (Guid tenant in new[] { kettle, other })
        {
            await SearchAsync(tenant, tag, daysAgo: 91);
            await SearchAsync(tenant, tag, daysAgo: 89);
            await DeliveryAsync(tenant, tag, daysAgo: 91);
            await DeliveryAsync(tenant, tag, daysAgo: 1);
            // A word no published listing has any more (D197).
            await api.ExecuteAsync("insert into opportunity.search_word (tenant_id, word) values (@t, @w)", ("t", tenant), ("w", stale));
        }

        string kettleWord = await api.ScalarAsync<string>("select word from opportunity.search_word where tenant_id = @t and word <> @w order by word limit 1", ("t", kettle), ("w", stale));
        await api.ExecuteAsync("delete from opportunity.search_word where tenant_id = @t and word = @w", ("t", kettle), ("w", kettleWord));

        IReadOnlyDictionary<string, long> swept = await SweepAsync(kettle);
        swept[DataClass.SearchLog].ShouldBe(1);
        swept[DataClass.NotificationDelivery].ShouldBe(1);
        swept["search_word"].ShouldBe(1, "the stale word goes");
        (await api.ScalarAsync<long>("select count(*) from opportunity.search_word where tenant_id = @t and word = @w", ("t", kettle), ("w", stale))).ShouldBe(0);
        (await api.ScalarAsync<long>("select count(*) from opportunity.search_word where tenant_id = @t and word = @w", ("t", kettle), ("w", kettleWord)))
            .ShouldBe(1, "a published listing's word that was missing comes back");
        (await api.ScalarAsync<long>("select count(*) from opportunity.search_word where tenant_id = @t and word = @w", ("t", other), ("w", stale)))
            .ShouldBe(1, "another tenant's list isn't Kettle's sweep's");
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
        (Guid listing, Guid org) = Listing(0);
        (Guid youth, _, Guid member) = await HouseholdAsync();
        Guid grownUp = (await HouseholdAsync()).Owner;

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

    [Fact]
    public async Task Applications_go_three_years_after_their_last_change_unless_open_or_enrolled_and_a_signed_one_is_emptied()
    {
        RequireDatabase();
        Guid t = api.Data.TenantId;
        // A household of its own and two listings, so any status can be made up.
        (Guid listing, Guid org) = Listing(0);
        Guid other = Listing(1).Id;
        (Guid user, Guid profile, Guid member) = await HouseholdAsync();

        async Task<Guid> ApplicationAsync(string status, int daysAgo, Guid? on = null)
        {
            Guid id = Guid.CreateVersion7();
            await api.ExecuteAsync(
                """
                insert into enrollment.application (id, tenant_id, listing_id, family_profile_id, family_member_id, submitted_by_user_id, status,
                                                    answers_snapshot, eligibility_result, is_eligible, priority_score, started_at, submitted_at,
                                                    decided_at, decided_by, decision_note, withdrawn_at, created_at, updated_at)
                values (@i, @t, @l, @p, @m, @u, @s, '{"income": "under 30k"}', '{"age": true}', true, 4.5,
                        now() - make_interval(days => @d + 10), now() - make_interval(days => @d + 5),
                        case when @s in ('accepted', 'declined', 'rejected') then now() - make_interval(days => @d) end,
                        case when @s in ('accepted', 'declined', 'rejected') then @u end, 'Lives outside the zone',
                        case when @s = 'withdrawn' then now() - make_interval(days => @d) end,
                        now() - make_interval(days => @d + 10), now() - make_interval(days => @d))
                """, ("i", id), ("t", t), ("l", on ?? listing), ("p", profile), ("m", member), ("u", user), ("s", status), ("d", daysAgo));
            await api.ExecuteAsync(
                "insert into enrollment.application_answer (application_id, question_key, value_text, is_sensitive) values (@a, 'income', 'under 30k', true)",
                ("a", id));
            return id;
        }

        Guid old = await ApplicationAsync("withdrawn", 1200);
        Guid recent = await ApplicationAsync("rejected", 100);
        Guid open = await ApplicationAsync("submitted", 1200, on: other);
        Guid enrolled = await ApplicationAsync("accepted", 1200);
        Guid enrolment = Guid.CreateVersion7();
        await api.ExecuteAsync(
            "insert into enrollment.enrollment (id, tenant_id, listing_id, family_member_id, org_id, application_id, status) values (@i, @t, @l, @m, @o, @a, 'active')",
            ("i", enrolment), ("t", t), ("l", listing), ("m", member), ("o", org), ("a", enrolled));
        await api.ExecuteAsync(
            "insert into enrollment.payment_intent (id, tenant_id, application_id, amount_cents, provider, provider_ref) values (gen_random_uuid(), @t, @a, 2500, 'test', @r)",
            ("t", t), ("a", old), ("r", old.ToString()));
        Guid signed = await ApplicationAsync("declined", 1200);
        Guid waiver = Guid.CreateVersion7();
        await api.ExecuteAsync(
            "insert into enrollment.waiver (id, tenant_id, org_id, title, body_md, body_hash, status) values (@w, @t, @o, @n, 'Body', '\\x01', 'published')",
            ("w", waiver), ("t", t), ("o", org), ("n", "Retention waiver " + ApiFixture.Letters()));
        await api.ExecuteAsync(
            """
            insert into enrollment.waiver_signature (id, tenant_id, waiver_id, application_id, family_member_id, signed_by_user_id, signer_role, typed_name, body_hash_signed, signed_at)
            values (gen_random_uuid(), @t, @w, @a, @m, @u, 'guardian', 'Pat Doe', '\x01', now() - interval '1205 days')
            """, ("t", t), ("w", waiver), ("a", signed), ("m", member), ("u", user));

        // Another county's sweep doesn't reach Kettle's applications.
        (await SweepAsync(await NewTenantAsync()))[DataClass.Application].ShouldBe(0);
        (await ApplicationsAsync(old, recent, open, enrolled, signed)).ShouldBe([old, recent, open, enrolled, signed]);

        (await SweepAsync(t))[DataClass.Application].ShouldBe(2, "the withdrawn one deleted, the signed one emptied");
        (await ApplicationsAsync(old, recent, open, enrolled, signed)).ShouldBe([recent, open, enrolled, signed]);
        (await AnswersAsync(old)).ShouldBe(0);
        (await api.ScalarAsync<bool>("select application_id is null from enrollment.payment_intent where provider_ref = @r", ("r", old.ToString())))
            .ShouldBeTrue("the payment stays without its application");
        (await AnswersAsync(recent)).ShouldBe(1);
        (await AnswersAsync(open)).ShouldBe(1, "an application still in a queue is held");
        (await AnswersAsync(enrolled)).ShouldBe(1, "its enrolment is active");
        (await AnswersAsync(signed)).ShouldBe(0);
        (await api.ScalarAsync<string>(
            """
            select status || ':' || answers_snapshot::text || ':' || eligibility_result::text || ':' || coalesce(is_eligible::text, '-') || ':'
                   || coalesce(priority_score::text, '-') || ':' || coalesce(decision_note, '-') || ':' || (decided_at < now() - interval '1199 days')
              from enrollment.application where id = @a
            """, ("a", signed))).ShouldBe("declined:{}:{}:-:-:-:true", "the signature still points at it, with its status and dates");

        // Its enrolment over, the next night's sweep takes the accepted one; the enrolment stays.
        await api.ExecuteAsync("update enrollment.enrollment set status = 'completed', ended_at = now() where id = @e", ("e", enrolment));
        (await SweepAsync(t))[DataClass.Application].ShouldBe(1);
        (await ApplicationsAsync(enrolled)).ShouldBeEmpty();
        (await api.ScalarAsync<bool>("select application_id is null from enrollment.enrollment where id = @e", ("e", enrolment))).ShouldBeTrue();
        (await SweepAsync(t))[DataClass.Application].ShouldBe(0);
    }

    [Fact]
    public async Task A_surveys_responses_go_together_once_it_is_over_and_the_newest_is_past_five_years()
    {
        RequireDatabase();
        Guid t = api.Data.TenantId;

        async Task<Guid> SurveyAsync(string status, int? closedDaysAgo, params int[] responsesDaysAgo)
        {
            Guid id = Guid.CreateVersion7();
            await api.ExecuteAsync(
                """
                insert into landscape.survey (id, tenant_id, survey_kind, title, definition, status, opens_at, closes_at, created_at)
                values (@i, @t, 'resident_needs', 'Retention survey', '{"questions": []}', @s, now() - interval '2000 days',
                        now() - make_interval(days => @c), now() - interval '2000 days')
                """, ("i", id), ("t", t), ("s", status), ("c", closedDaysAgo is { } c ? c : DBNull.Value));
            foreach (int days in responsesDaysAgo)
            {
                Guid response = Guid.CreateVersion7();
                await api.ExecuteAsync(
                    """
                    insert into landscape.survey_response (id, tenant_id, survey_id, age_band, answers, started_at, submitted_at)
                    values (@r, @t, @s, 'adult', '{"q1": "yes"}', now() - make_interval(days => @d + 1), now() - make_interval(days => @d));
                    insert into landscape.survey_answer (response_id, question_key, value_text) values (@r, 'q1', 'yes');
                    insert into landscape.reported_barrier (id, tenant_id, response_id, barrier_kind, age_band, reported_at)
                    values (gen_random_uuid(), @t, @r, 'transportation', 'adult', now() - make_interval(days => @d));
                    """, ("r", response), ("t", t), ("s", id), ("d", days));
            }

            return id;
        }

        // Closed, its newest response over five years ago; open but its window long shut; closed
        // with a response 100 days ago; and open with no end, its only response old.
        Guid over = await SurveyAsync("closed", 1840, 1900, 1850);
        Guid lapsed = await SurveyAsync("open", 1840, 1900);
        Guid recent = await SurveyAsync("closed", 50, 1900, 100);
        Guid running = await SurveyAsync("open", null, 1900);

        (await SweepAsync(await NewTenantAsync()))[DataClass.SurveyResponse].ShouldBe(0);
        (await SweepAsync(t))[DataClass.SurveyResponse].ShouldBe(3, "the closed survey's two and the lapsed one's");
        (await ResponsesAsync(over)).ShouldBe("0:0:0");
        (await ResponsesAsync(lapsed)).ShouldBe("0:0:0");
        (await ResponsesAsync(recent)).ShouldBe("2:2:2", "its newest response is 100 days old, so its old one stays too");
        (await ResponsesAsync(running)).ShouldBe("1:1:1", "it's still open");
        (await api.ScalarAsync<long>("select count(*) from landscape.survey where id in (@a, @b)", ("a", over), ("b", lapsed))).ShouldBe(2, "the surveys stay");
        (await SweepAsync(t))[DataClass.SurveyResponse].ShouldBe(0);
    }

    [Fact]
    public async Task Media_goes_with_its_bytes_two_years_after_nothing_pointed_at_it()
    {
        RequireDatabase();
        Guid t = api.Data.TenantId;
        Guid org = await api.ScalarAsync<Guid>("select id from directory.organisation where tenant_id = @t order by id limit 1", ("t", t));
        Guid user = await api.ScalarAsync<Guid>("select id from identity.app_user where tenant_id = @t order by id limit 1", ("t", t));
        Guid space = Guid.CreateVersion7();
        Guid post = Guid.CreateVersion7();
        await api.ExecuteAsync(
            """
            insert into community.space (id, tenant_id, org_id, space_kind, name) values (@s, @t, @o, 'interest_club', 'Media club');
            insert into community.post (id, tenant_id, space_id, author_user_id, author_is_minor, body, state, published_at)
            values (@p, @t, @s, @u, false, 'A post', 'published', now());
            """, ("s", space), ("t", t), ("o", org), ("p", post), ("u", user));

        // A picture with its bytes and a smaller copy's, unowned since the day given.
        async Task<Guid> PictureAsync(int? unownedDaysAgo)
        {
            Guid id = Guid.CreateVersion7();
            string key = "retention/" + id.ToString("N");
            await api.ExecuteAsync(
                """
                insert into platform.media_object (id, tenant_id, object_key, content_type, byte_size, sha256, unowned_since)
                values (@i, @t, @k, 'image/png', 1, '\x00', now() - make_interval(days => @d));
                insert into platform.media_blob (tenant_id, object_key, content_type, bytes, sha256) values (@t, @k, 'image/png', '\x01', '\x00');
                insert into platform.media_variant (tenant_id, media_id, size, object_key, content_type, byte_size, sha256, width, height)
                values (@t, @i, 480, @k || '-480', 'image/webp', 1, '\x00', 480, 480);
                insert into platform.media_blob (tenant_id, object_key, content_type, bytes, sha256) values (@t, @k || '-480', 'image/webp', '\x01', '\x00');
                """, ("i", id), ("t", t), ("k", key), ("d", unownedDaysAgo is { } d ? d : DBNull.Value));
            return id;
        }

        // Unowned 800 days; unowned 100 days; stamped 800 days ago but on a post again; on the post
        // and never stamped; and unowned but never stamped.
        Guid gone = await PictureAsync(800);
        Guid waiting = await PictureAsync(100);
        Guid reused = await PictureAsync(800);
        Guid used = await PictureAsync(null);
        Guid fresh = await PictureAsync(null);
        await api.ExecuteAsync(
            "insert into community.post_media (post_id, media_id, alt_text) values (@p, @a, 'A drawing'), (@p, @b, 'A photo')",
            ("p", post), ("a", reused), ("b", used));

        (await SweepAsync(await NewTenantAsync()))[DataClass.Media].ShouldBe(0);
        (await MediaAsync(gone)).ShouldBe("1:2:old", "another county's sweep doesn't touch Kettle's");

        (await SweepAsync(t))[DataClass.Media].ShouldBe(1);
        (await MediaAsync(gone)).ShouldBe("0:0:", "the picture, its copy and both blobs go");
        (await MediaAsync(waiting)).ShouldBe("1:2:recent");
        (await MediaAsync(reused)).ShouldBe("1:2:", "on a post again, it no longer waits");
        (await MediaAsync(used)).ShouldBe("1:2:");
        (await MediaAsync(fresh)).ShouldBe("1:2:recent", "unowned from tonight");
        (await api.ScalarAsync<string>("select actor_kind from platform.audit_event where action = 'media.removed' and @a = any(subject_ids)", ("a", gone)))
            .ShouldBe("job");

        // The post gone some other way, its pictures wait from then, not from when they were stamped before.
        await api.ExecuteAsync("delete from community.post_media where post_id = @p", ("p", post));
        (await SweepAsync(t))[DataClass.Media].ShouldBe(0);
        (await MediaAsync(reused)).ShouldBe("1:2:recent");
    }

    [Fact]
    public async Task Every_column_that_points_at_media_has_an_index_of_its_own()
    {
        RequireDatabase();
        const string Owners =
            """
            from pg_constraint k
            join pg_class c on c.oid = k.conrelid
            cross join lateral unnest(k.conkey) as u(col)
            join pg_attribute a on a.attrelid = k.conrelid and a.attnum = u.col
            where k.contype = 'f' and k.confrelid = 'platform.media_object'::regclass
              and k.conrelid <> 'platform.media_variant'::regclass and not c.relispartition
            """;
        (await api.ScalarAsync<long>("select count(*) " + Owners)).ShouldBeGreaterThan(20);
        (await api.ScalarAsync<string>(
            "select coalesce(string_agg(c.relname || '.' || a.attname, ', '), '') " + Owners
            + " and not exists (select 1 from pg_index i where i.indrelid = k.conrelid and i.indkey[0] = u.col)"))
            .ShouldBeEmpty("the media sweep (D181), and the key's own check when a picture is deleted, look a picture up in each");
    }

    /// <summary>
    /// A picture's object and blob rows (its own and its copies') and how long it's waited: old (past
    /// two years), recent, or nothing.
    /// </summary>
    private Task<string> MediaAsync(Guid media) => api.ScalarAsync<string>(
        """
        select (select count(*) from platform.media_object where id = @m) || ':'
            || (select count(*) from platform.media_blob where object_key like 'retention/' || replace(@m::text, '-', '') || '%') || ':'
            || coalesce((select case when unowned_since < now() - interval '731 days' then 'old' when unowned_since is not null then 'recent' end
                           from platform.media_object where id = @m), '')
        """, ("m", media));

    /// <summary>A survey's responses, answers and reported barriers, as counts.</summary>
    private Task<string> ResponsesAsync(Guid survey) => api.ScalarAsync<string>(
        """
        select (select count(*) from landscape.survey_response where survey_id = @s) || ':'
            || (select count(*) from landscape.survey_answer a join landscape.survey_response r on r.id = a.response_id where r.survey_id = @s) || ':'
            || (select count(*) from landscape.reported_barrier b join landscape.survey_response r on r.id = b.response_id where r.survey_id = @s)
        """, ("s", survey));

    private Task<long> AnswersAsync(Guid application) =>
        api.ScalarAsync<long>("select count(*) from enrollment.application_answer where application_id = @a", ("a", application));

    private async Task<Guid[]> ApplicationsAsync(params Guid[] ids)
    {
        string left = await api.ScalarAsync<string>(
            "select coalesce(string_agg(id::text, ','), '') from enrollment.application where id = any(@i)", ("i", ids));
        return [.. ids.Where(i => left.Contains(i.ToString(), StringComparison.Ordinal))];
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

    /// <summary>One of Kettle's published listings and its organisation.</summary>
    private (Guid Id, Guid OrgId) Listing(int index) =>
        api.Data.Listings.Where(l => l.Status == "published").OrderBy(l => l.Id).Select(l => (l.Id, l.OrgId)).ElementAt(index);

    /// <summary>A grown-up's account and household of their own in Kettle, with one member.</summary>
    private async Task<(Guid Owner, Guid Profile, Guid Member)> HouseholdAsync()
    {
        (Guid owner, Guid profile, Guid member) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        string email = $"retention-{ApiFixture.Letters()}@example.org";
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into enrollment.family_profile (id, tenant_id, owner_user_id) values (@p, @t, @u);
            insert into enrollment.family_member (id, tenant_id, family_profile_id, member_role, first_name_enc, last_name_enc)
            values (@m, @t, @p, 'guardian', '', '');
            """, ("u", owner), ("t", api.Data.TenantId), ("e", email), ("p", profile), ("m", member));
        return (owner, profile, member);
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
        services.AddTenantUpkeep<SearchWordUpkeep>();
        services.AddBrightTimeDbContext<CommunityDbContext>(jobs, CommunityDbContext.SchemaName, CommunityDbContext.MigrationsHistoryTable);
        services.AddSingleton<IVirusScanner, TestPatternScanner>();
        services.AddScoped<IObjectStore, DatabaseObjectStore>();
        services.AddScoped<IMediaLibrary, MediaLibrary>();
        services.AddRetentionPruner<PostPruner>();
        services.AddRetentionPruner<MessagePruner>();
        services.AddBrightTimeDbContext<AttendanceDbContext>(jobs, AttendanceDbContext.SchemaName, AttendanceDbContext.MigrationsHistoryTable);
        services.AddRetentionPruner<AttendancePruner>();
        services.AddBrightTimeDbContext<EnrollmentDbContext>(jobs, EnrollmentDbContext.SchemaName, EnrollmentDbContext.MigrationsHistoryTable);
        services.AddRetentionPruner<ApplicationPruner>();
        services.AddBrightTimeDbContext<LandscapeDbContext>(jobs, LandscapeDbContext.SchemaName, LandscapeDbContext.MigrationsHistoryTable);
        services.AddRetentionPruner<SurveyResponsePruner>();
        services.AddRetentionPruner<MediaPruner>();
        services.AddScoped<RetentionSweepHandler>();

        await using ServiceProvider worker = services.BuildServiceProvider();
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        TenantContext context = scope.ServiceProvider.GetRequiredService<TenantContext>();
        context.SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
        context.SetActor(UserId.None, ActorKind.Job);
        return await scope.ServiceProvider.GetRequiredService<RetentionSweepHandler>().SweepAsync(bookNext: true, Ct);
    }
}

using BrightTime.Abstractions.Messaging;
using BrightTime.Hosting.Localisation;
using BrightTime.Hosting.Mail;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.Modules.Workforce.Training;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// Workforce's morning notices (D136). A completion running out within 30 days is warned of once,
/// and one that ran out yesterday is told of once, in the inbox and by email; a retired course's,
/// one completed lately with a short validity, and one long run out are left alone. A second
/// sweep says nothing. The hours digest tells the organisation's owner who may approve hours that
/// hours have waited, with how many. The next morning's sweep is booked once.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class WorkforceNoticeSweepTests(DatabaseFixture database)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Cs => database.ConnectionString;

    [Fact]
    public async Task Training_running_out_is_told_once_by_inbox_and_email_and_waiting_hours_digested()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        Guid tenant = UuidV7.NewId();
        Guid org = UuidV7.NewId();
        Guid trainee = UuidV7.NewId();
        Guid owner = UuidV7.NewId();
        Guid mentor = UuidV7.NewId();
        Guid role = UuidV7.NewId();
        Guid live = UuidV7.NewId();
        Guid other = UuidV7.NewId();
        Guid retired = UuidV7.NewId();
        Guid warn = UuidV7.NewId();
        Guid lapse = UuidV7.NewId();
        Guid gig = UuidV7.NewId();
        Guid assignment = UuidV7.NewId();
        string traineeEmail = $"trainee-{trainee:N}@example.org";
        string slug = "first-aid-" + live.ToString("N")[..8];
        DateOnly today = SystemClock.Instance.TodayIn(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));

        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            await Sql.SeedTenantAsync(connection, tenant, "notices-" + tenant.ToString("N"));
            await Sql.ExecAsync(connection, null,
                """
                insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed, security_stamp, concurrency_stamp, account_kind, status)
                values (@a, @t, @ae, upper(@ae), @ae, upper(@ae), true, 's', 'c', 'adult', 'active'),
                       (@o, @t, @oe, upper(@oe), @oe, upper(@oe), true, 's', 'c', 'adult', 'active'),
                       (@m, @t, @me, upper(@me), @me, upper(@me), true, 's', 'c', 'adult', 'active');
                insert into identity.app_role (id, tenant_id, name, normalized_name, concurrency_stamp) values (@r, @t, 'provider_admin', 'PROVIDER_ADMIN', 'c');
                insert into identity.app_role_claim (role_id, claim_type, claim_value) values (@r, 'brighttime:perm', 'hours.approve');
                insert into identity.app_user_role (user_id, role_id) values (@o, @r);
                insert into directory.organisation (id, tenant_id, legal_name, display_name, slug, org_kind)
                values (@org, @t, 'Riverbend Swim Inc.', 'Riverbend Swim', @oslug, 'nonprofit');
                insert into directory.org_membership (id, tenant_id, org_id, user_id, org_role, status, joined_at)
                values (gen_random_uuid(), @t, @org, @o, 'owner', 'active', now()),
                       (gen_random_uuid(), @t, @org, @a, 'staff', 'active', now()),
                       (gen_random_uuid(), @t, @org, @m, 'mentor', 'active', now());
                insert into workforce.course (id, tenant_id, slug, title, delivery, validity_months, status, published_at)
                values (@c1, @t, @s1, 'First aid', 'self_paced', 12, 'published', now()),
                       (@c2, @t, @s2, 'Safeguarding', 'self_paced', 12, 'published', now()),
                       (@c3, @t, @s3, 'Old course', 'self_paced', 12, 'retired', now());
                insert into workforce.course_enrollment (id, tenant_id, course_id, user_id, started_at, completed_at, expires_on)
                values (@e1, @t, @c1, @a, now() - interval '2 years', now() - interval '2 years', @soon),
                       (@e2, @t, @c2, @a, now() - interval '2 years', now() - interval '2 years', @yesterday),
                       (gen_random_uuid(), @t, @c3, @a, now() - interval '2 years', now() - interval '2 years', @soon),
                       (gen_random_uuid(), @t, @c1, @o, now() - interval '5 days', now() - interval '5 days', @soon),
                       (gen_random_uuid(), @t, @c2, @m, now() - interval '2 years', now() - interval '2 years', @long_ago);
                insert into workforce.mentor_profile (user_id, tenant_id, display_name, status, is_searchable) values (@m, @t, 'Robin', 'active', true);
                insert into workforce.gig (id, tenant_id, org_id, title, description, compensation_kind, openings, filled_count, status, is_virtual)
                values (@g, @t, @org, 'Homework club', 'Help with homework.', 'volunteer', 1, 1, 'filled', true);
                insert into workforce.gig_assignment (id, tenant_id, gig_id, mentor_user_id, org_id, started_on, status, clearance_verified_at, training_verified_at)
                values (@as, @t, @g, @m, @org, @started, 'active', now(), now());
                insert into workforce.hours_log (id, tenant_id, assignment_id, worked_on, minutes, submitted_at)
                values (gen_random_uuid(), @t, @as, @started, 90, now() - interval '5 days'),
                       (gen_random_uuid(), @t, @as, @started + 1, 60, now() - interval '1 day');
                """,
                [("t", tenant), ("a", trainee), ("ae", traineeEmail), ("o", owner), ("oe", $"owner-{owner:N}@example.org"), ("m", mentor), ("me", $"mentor-{mentor:N}@example.org"),
                 ("r", role), ("org", org), ("oslug", "riverbend-" + org.ToString("N")[..8]),
                 ("c1", live), ("c2", other), ("c3", retired), ("s1", slug), ("s2", "safeguarding-" + other.ToString("N")[..8]), ("s3", "old-" + retired.ToString("N")[..8]),
                 ("e1", warn), ("e2", lapse), ("soon", today.AddDays(10)), ("yesterday", today.AddDays(-1)), ("long_ago", today.AddDays(-20)),
                 ("g", gig), ("as", assignment), ("started", today.AddDays(-10))]);
        }

        RecordingMail mail = new();
        string queue = "notices-" + tenant.ToString("N")[..8];
        await using ServiceProvider worker = TestHost.Worker(Cs, queue, services =>
        {
            string jobs = TestHost.As(Cs, TestHost.JobsLogin);
            services.AddScoped<IAuditWriter>(sp => new AuditTrail(
                sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>(), sp.GetRequiredService<NpgsqlDataSource>()));
            services.AddBrightTimeDbContext<IdentityDbContext>(jobs, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
            services.AddBrightTimeDbContext<WorkforceDbContext>(jobs, WorkforceDbContext.SchemaName, WorkforceDbContext.MigrationsHistoryTable);
            services.AddScoped<IIdentityQueries, IdentityQueries>();
            services.AddBrightTimeText(hasDatabase: true);
            services.AddSingleton<ISiteAddress>(new FixedSite());
            services.AddSingleton<IEmailSender>(mail);
            services.AddJobHandler<WorkforceNoticeSweepHandler>();
            services.AddJobHandler<TrainingMailHandler>();
        });

        // The day's training notices: one warned, one lapsed, the rest left alone; a second time, nothing.
        (await TrainingAsync(worker, tenant, today)).ShouldBe((1, 1));
        (await TrainingAsync(worker, tenant, today)).ShouldBe((0, 0));
        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        async Task<string> NoticeAsync(Guid id) => await Sql.ScalarAsync<string>(check, null,
            "select coalesce(expiry_notice, '-') || ':' || coalesce(expiry_notice_for::text, '-') from workforce.course_enrollment where id = @id", [("id", id)]);
        (await NoticeAsync(warn)).ShouldBe($"expiring:{today.AddDays(10):yyyy-MM-dd}");
        (await NoticeAsync(lapse)).ShouldBe($"lapsed:{today.AddDays(-1):yyyy-MM-dd}");
        (await Sql.ScalarAsync<long>(check, null, "select count(*) from workforce.course_enrollment where tenant_id = @t and expiry_notice is not null", [("t", tenant)]))
            .ShouldBe(2, "a retired course's, a recent short one, and one long run out aren't told");
        (await Sql.ScalarAsync<long>(check, null,
                "select count(*) from platform.outbox_message where tenant_id = @t and message_type = 'platform.notification.requested' and payload::text like '%training_expiring%'",
                [("t", tenant)]))
            .ShouldBe(2);
        (await Sql.ScalarAsync<long>(check, null, "select count(*) from platform.job where tenant_id = @t and job_type = 'workforce.training_email'", [("t", tenant)])).ShouldBe(2);

        // The hours digest: the owner, who may approve hours, hears of the two waiting.
        await using (AsyncServiceScope scope = worker.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), Locale.English);
            (await scope.ServiceProvider.GetRequiredService<WorkforceNoticeSweepHandler>().HoursDigestAsync(today, Ct)).ShouldBe(1);
        }

        (await Sql.ScalarAsync<string>(check, null,
                "select payload::text from platform.outbox_message where tenant_id = @t and payload::text like '%hours_waiting%'", [("t", tenant)]))
            .ShouldSatisfyAllConditions(
                p => p.ShouldContain(owner.ToString()),
                p => p.ShouldContain("\"count\": \"2\""),
                p => p.ShouldContain($"/provider/orgs/{org:D}/hours"));

        // The whole sweep books tomorrow's, once.
        await using (AsyncServiceScope scope = worker.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            await scope.ServiceProvider.GetRequiredService<WorkforceNoticeSweepHandler>().SweepAsync(bookNext: true, Ct);
        }

        (await Sql.ScalarAsync<bool>(check, null,
            "select run_after > now() from platform.job where tenant_id = @t and job_type = 'workforce.notice_sweep' and state = 'ready'", [("t", tenant)])).ShouldBeTrue();

        // The emails: to the trainee, naming the course, linking to it.
        await Sql.ExecAsync(check, null, "update platform.job set queue = @q where tenant_id = @t and job_type = 'workforce.training_email'", [("q", queue), ("t", tenant)]);
        await worker.GetRequiredService<JobRunner>().DrainAsync(Ct);
        mail.Sent.Count.ShouldBe(2, await Sql.ScalarAsync<string>(check, null, "select string_agg(state || ' ' || coalesce(last_error, '-') || ' ' || queue, '; ') from platform.job where tenant_id = @t and job_type = 'workforce.training_email'", [("t", tenant)]));
        mail.Sent.ShouldAllBe(m => m.To == traineeEmail);
        mail.Sent.ShouldContain(m => Plain(m.Subject).StartsWith("Your First aid training runs out on", StringComparison.Ordinal)
                                     && m.TextBody.Contains($"https://kettle.test/training/{slug}", StringComparison.Ordinal));
        mail.Sent.ShouldContain(m => Plain(m.Subject) == "Your Safeguarding training has run out");
        mail.Sent.ShouldAllBe(m => !m.TextBody.Contains("email.training", StringComparison.Ordinal));

        await using (AsyncServiceScope scope = worker.CreateAsyncScope())
        {
            await Sql.ExecAsync(check, null, "delete from platform.job where tenant_id = @t", [("t", tenant)]);
            (await WorkforceNoticeScheduler.BookAsync(scope.ServiceProvider, new TenantId(tenant), Ct)).ShouldBeTrue();
            (await WorkforceNoticeScheduler.BookAsync(scope.ServiceProvider, new TenantId(tenant), Ct)).ShouldBeFalse("a sweep already waiting absorbs the booking");
        }
    }

    /// <summary>Without the isolation marks names are wrapped in.</summary>
    private static string Plain(string text) => text.Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    private static async Task<(int Warned, int Lapsed)> TrainingAsync(ServiceProvider worker, Guid tenant, DateOnly today)
    {
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), Locale.English);
        return await scope.ServiceProvider.GetRequiredService<WorkforceNoticeSweepHandler>().TrainingAsync(today, Ct);
    }

    private sealed class FixedSite : ISiteAddress
    {
        public Task<Uri> BaseUrlAsync(CancellationToken cancellationToken = default) => Task.FromResult(new Uri("https://kettle.test/"));
    }

    private sealed class RecordingMail : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public Task<DeliveryReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            lock (Sent)
            {
                Sent.Add(message);
            }

            return Task.FromResult(new DeliveryReceipt(true, "test"));
        }
    }
}

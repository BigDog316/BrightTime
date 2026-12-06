using System.Collections.Concurrent;
using BrightTime.Abstractions.Messaging;
using BrightTime.Hosting.Localisation;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Consent;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Notifications;
using BrightTime.Modules.Notifications.Contracts;
using BrightTime.Modules.Notifications.Emails;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Notifications.Retention;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.Seed;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// One notification email a day (D195), on the worker: what isn't a reminder waits for the
/// morning, booked once for the day; reminders still come at once; the day's email lists what is
/// still wanted and not past its time, with one link that stops every kind; and what waited is
/// gone once it's sent, or once it can't be. On the seeded Kettle tenant, in a database of its own.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class DailyEmailTests(DatabaseFixture database)
{
    private const string DatabaseName = "brighttime_dailyemailtest";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class RecordingEmailSender : IEmailSender
    {
        public ConcurrentQueue<EmailMessage> Sent { get; } = new();

        public Task<DeliveryReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(message);
            return Task.FromResult(new DeliveryReceipt(true, "<" + Guid.NewGuid().ToString("N") + "@kettle.example>"));
        }
    }

    private sealed class FixedSite : ISiteAddress
    {
        public Task<Uri> BaseUrlAsync(CancellationToken cancellationToken = default) => Task.FromResult(new Uri("https://kettle.example/"));
    }

    private static DateTimeOffset At(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void The_day_s_email_goes_at_the_first_send_time_after_now_in_the_county_s_zone()
    {
        TimeZoneInfo york = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        DailyEmailSchedule seven = DailyEmailSchedule.Default;

        seven.NextAfter(At("2026-12-06T11:59:00Z"), york).ShouldBe(At("2026-12-06T12:00:00Z"), "06:59 in New York: this morning");
        seven.NextAfter(At("2026-12-06T12:00:00Z"), york).ShouldBe(At("2026-12-07T12:00:00Z"), "07:00 exactly: tomorrow's");
        seven.NextAfter(At("2026-07-01T20:00:00Z"), york).ShouldBe(At("2026-07-02T11:00:00Z"), "summer time: 07:00 EDT");

        // 02:30 doesn't exist on the morning the clocks go forward: the first time after it does.
        new DailyEmailSchedule(new TimeOnly(2, 30)).NextAfter(At("2026-03-08T05:00:00Z"), york)
            .ShouldBe(At("2026-03-08T07:30:00Z"));
    }

    [Fact]
    public async Task What_isn_t_a_reminder_waits_for_one_email_in_the_morning_with_a_link_that_stops_them_all()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        (string cs, SeedData data, _) = await KettleDatabase.CreateAsync(database.ConnectionString, DatabaseName, Ct);
        Guid tenant = data.TenantId;
        string email = "admin@" + data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).First().Slug + ".example.org";
        Guid user = SeedIds.For("user/" + email);

        string queue = "daily-" + Guid.NewGuid().ToString("N")[..8];
        RecordingEmailSender mail = new();
        IConfiguration keys = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKeys:0:Version"] = "1",
            ["Security:DataKeys:0:KeyRef"] = "test-master",
            ["Security:Keys:test-master"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()),
        }).Build();

        await using ServiceProvider worker = TestHost.Worker(cs, queue, services =>
        {
            string jobs = TestHost.As(cs, TestHost.JobsLogin);
            services.AddBrightTimeDbContext<IdentityDbContext>(jobs, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
            services.AddScoped<IIdentityQueries, IdentityQueries>();
            services.AddScoped(sp => new AuditTrail(
                sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>(), sp.GetRequiredService<NpgsqlDataSource>()));
            services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
            services.AddSingleton<IAuditRequestInfo>(NoAuditRequestInfo.Instance);
            services.AddScoped<Guardianship>();
            services.AddScoped<IAccountPhones, AccountPhoneStore>();
            services.AddBrightTimeDbContext<NotificationsDbContext>(jobs, NotificationsDbContext.SchemaName, NotificationsDbContext.MigrationsHistoryTable);
            services.AddFieldEncryption(keys, development: false);
            services.AddBrightTimeText(hasDatabase: true);
            services.AddScoped<ISiteAddress, FixedSite>();
            services.AddSingleton<IEmailSender>(mail);
            services.AddNotificationDelivery();
        });

        await using NpgsqlConnection db = await Sql.OpenAsync(cs, Ct);
        await Sql.ExecAsync(db, null, "update identity.app_user set email_confirmed = true, status = 'active', locale = 'en' where id = @u", [("u", user)]);
        await Sql.ExecAsync(db, null,
            """
            insert into notify.preference (user_id, tenant_id, notification_kind, channel, is_enabled)
            select @u, @t, k, 'email', true from unnest(array['new_message', 'badge_awarded', 'session_reminder']) k;
            insert into notify.email_digest (user_id, tenant_id) values (@u, @t);
            """, [("u", user), ("t", tenant)]);

        async Task NotifyAsync(string kind, string key, Dictionary<string, string> args, string link, DateTimeOffset? expires = null)
        {
            await using AsyncServiceScope scope = worker.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            await ActivatorUtilities.CreateInstance<NotificationRequestedHandler>(scope.ServiceProvider).HandleAsync(
                new NotificationRequested(user, kind, key, args, link, "daily-" + Guid.NewGuid().ToString("N"), expires), Ct);
        }

        async Task<long> CountAsync(string sql) => await Sql.ScalarAsync<long>(db, null, sql, [("u", user)]);

        DateTimeOffset before = DateTimeOffset.UtcNow;
        await NotifyAsync("new_message", "notify.message.new", new() { ["org"] = "Kettle Rowing" }, "/messages/1");
        await NotifyAsync("new_message", "notify.message.new", new() { ["org"] = "Pottery Club" }, "/messages/2");
        await NotifyAsync("badge_awarded", "notify.badge.awarded", new() { ["org"] = "Pottery Club", ["badge"] = "Wheel" }, "/portfolio");
        await NotifyAsync("new_message", "notify.message.new", new() { ["org"] = "Gone Already" }, "/messages/3", DateTimeOffset.UtcNow.AddMinutes(-1));
        await NotifyAsync("session_reminder", "notify.reminder.session",
            new() { ["listing"] = "Pottery Club", ["at"] = "2026-12-06T20:00:00Z" }, "/listings/pottery-club", DateTimeOffset.UtcNow.AddHours(2));

        // Four wait; the reminder doesn't, and has its own email booked. One day's email is booked, for 07:00 (the zone here is UTC).
        (await CountAsync("select count(*) from notify.digest_item where user_id = @u")).ShouldBe(4);
        (await CountAsync("select count(*) from platform.job where job_type = 'notify.send_email'")).ShouldBe(1);
        (await CountAsync("select count(*) from platform.job where job_type = 'notify.send_daily_email'")).ShouldBe(1);
        DateTimeOffset runAfter = new(DateTime.SpecifyKind(
            await Sql.ScalarAsync<DateTime>(db, null, "select run_after from platform.job where job_type = 'notify.send_daily_email'", []), DateTimeKind.Utc));
        runAfter.ShouldBe(DailyEmailSchedule.Default.NextAfter(before, TimeZoneInfo.Utc), TimeSpan.FromSeconds(1));
        runAfter.UtcDateTime.TimeOfDay.ShouldBe(TimeSpan.FromHours(7));

        // Badges switched off by email before the morning: left out.
        await Sql.ExecAsync(db, null, "update notify.preference set is_enabled = false where user_id = @u and notification_kind = 'badge_awarded' and channel = 'email'", [("u", user)]);

        // The morning comes.
        await Sql.ExecAsync(db, null, "update platform.job set queue = @q, run_after = now() where job_type = 'notify.send_daily_email'", [("q", queue)]);
        await TestHost.DrainAsync(worker, Ct);

        EmailMessage sent = mail.Sent.ShouldHaveSingleItem();
        sent.To.ShouldBe(email);
        sent.Subject.ShouldBe("Your notifications from BrightTime");
        sent.TextBody.ShouldContain("Kettle Rowing");
        sent.TextBody.ShouldContain("Pottery Club");
        sent.TextBody.IndexOf("Pottery Club", StringComparison.Ordinal).ShouldBeLessThan(sent.TextBody.IndexOf("Kettle Rowing", StringComparison.Ordinal), "newest first");
        sent.TextBody.ShouldNotContain("Wheel", customMessage: "switched off since");
        sent.TextBody.ShouldNotContain("Gone Already", customMessage: "past its time");
        sent.HtmlBody.ShouldContain("href=\"https://kettle.example/messages/1\"");
        sent.HtmlBody.ShouldContain("href=\"https://kettle.example/account/notifications\"");
        sent.TextBody.ShouldContain("You get one email a day because you chose it in Notification settings.");
        string oneClick = sent.Headers!["List-Unsubscribe"];
        string token = Uri.UnescapeDataString(oneClick[(oneClick.IndexOf("?t=", StringComparison.Ordinal) + 3)..^1]);
        token.Split('.')[1].ShouldBe(EmailUnsubscribe.AllKinds);

        (await Sql.ScalarAsync<string>(db, null,
            "select state || ' ' || template_key from notify.delivery where user_id = @u and channel = 'email'", [("u", user)])).ShouldBe("sent email.digest");
        (await CountAsync("select count(*) from notify.digest_item where user_id = @u")).ShouldBe(0, "what waited is gone once sent");

        // The link stops every kind of notification email for that person.
        await using (AsyncServiceScope scope = worker.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            (await scope.ServiceProvider.GetRequiredService<EmailUnsubscribe>().ApplyAsync(token, Ct)).ShouldBe(new UnsubscribeLink(user, EmailUnsubscribe.AllKinds));
        }

        (await CountAsync("select count(*) from notify.preference where user_id = @u and channel = 'email' and is_enabled")).ShouldBe(0);
        (await CountAsync("select count(*) from notify.preference where user_id = @u and channel = 'email'"))
            .ShouldBe(NotificationKinds.UserConfigurable.Count, "every kind is now off by email, not only the ones chosen");

        // Nothing still wanted by the morning: no email, nothing recorded, and what waited is gone.
        await Sql.ExecAsync(db, null, "update notify.preference set is_enabled = true where user_id = @u and notification_kind = 'new_message' and channel = 'email'", [("u", user)]);
        await NotifyAsync("new_message", "notify.message.new", new() { ["org"] = "Kettle Rowing" }, "/messages/4");
        await Sql.ExecAsync(db, null, "update notify.preference set is_enabled = false where user_id = @u and channel = 'email'", [("u", user)]);
        await Sql.ExecAsync(db, null, "update platform.job set queue = @q, run_after = now() where job_type = 'notify.send_daily_email' and state = 'ready'", [("q", queue)]);
        await TestHost.DrainAsync(worker, Ct);
        mail.Sent.Count.ShouldBe(1);
        (await CountAsync("select count(*) from notify.delivery where user_id = @u and channel = 'email'")).ShouldBe(1);
        (await CountAsync("select count(*) from notify.digest_item where user_id = @u")).ShouldBe(0);

        // Back to "as each comes" (D196): what waited goes now, in one email, and the morning sends nothing.
        await Sql.ExecAsync(db, null, "update notify.preference set is_enabled = true where user_id = @u and notification_kind = 'new_message' and channel = 'email'", [("u", user)]);
        await NotifyAsync("new_message", "notify.message.new", new() { ["org"] = "Switched Back" }, "/messages/5");
        (await CountAsync("select count(*) from notify.digest_item where user_id = @u")).ShouldBe(1);
        await using (AsyncServiceScope scope = worker.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            NotificationPreferences preferences = ActivatorUtilities.CreateInstance<NotificationPreferences>(scope.ServiceProvider);
            NotificationSettings now = await preferences.GetAsync(new UserId(user), Ct);
            now.DailyEmail.ShouldBe(true);
            (await preferences.SetAsync(new UserId(user), now with { DailyEmail = false }, Ct)).Value.DailyEmail.ShouldBe(false);
        }

        (await CountAsync("select count(*) from notify.email_digest where user_id = @u")).ShouldBe(0);
        (await CountAsync("select count(*) from platform.job where job_type = 'notify.send_daily_email' and state = 'ready' and run_after <= now()")).ShouldBe(1, "booked for now");
        await Sql.ExecAsync(db, null, "update platform.job set queue = @q where job_type = 'notify.send_daily_email' and state = 'ready' and run_after <= now()", [("q", queue)]);
        await TestHost.DrainAsync(worker, Ct);
        mail.Sent.Count.ShouldBe(2);
        mail.Sent.Last().TextBody.ShouldContain("Switched Back");
        (await CountAsync("select count(*) from notify.digest_item where user_id = @u")).ShouldBe(0);
        await Sql.ExecAsync(db, null, "update platform.job set queue = @q, run_after = now() where job_type = 'notify.send_daily_email' and state = 'ready'", [("q", queue)]);
        await TestHost.DrainAsync(worker, Ct);
        mail.Sent.Count.ShouldBe(2, "the morning's email has nothing left to send");

        // Switching back with nothing waiting books nothing.
        await using (AsyncServiceScope scope = worker.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            NotificationPreferences preferences = ActivatorUtilities.CreateInstance<NotificationPreferences>(scope.ServiceProvider);
            NotificationSettings now = await preferences.GetAsync(new UserId(user), Ct);
            await preferences.SetAsync(new UserId(user), now with { DailyEmail = true }, Ct);
            await preferences.SetAsync(new UserId(user), now with { DailyEmail = false }, Ct);
        }

        (await CountAsync("select count(*) from platform.job where job_type = 'notify.send_daily_email' and state = 'ready'")).ShouldBe(0);

        // What a daily email never took is forgotten by the nightly sweep after the tenant's period (D196).
        await Sql.ExecAsync(db, null,
            """
            insert into notify.digest_item (id, tenant_id, user_id, notification_kind, title_key, created_at)
            values (gen_random_uuid(), @t, @u, 'new_message', 'notify.message.new', now() - interval '8 days'),
                   (gen_random_uuid(), @t, @u, 'new_message', 'notify.message.new', now() - interval '6 days');
            """, [("u", user), ("t", tenant)]);
        (await Sql.ScalarAsync<int>(db, null, "select retain_days from platform.retention_policy where tenant_id = @t and data_class = 'daily_email_item'", [("t", tenant)]))
            .ShouldBe(7);
        await using (AsyncServiceScope scope = worker.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            DigestItemPruner pruner = ActivatorUtilities.CreateInstance<DigestItemPruner>(scope.ServiceProvider);
            pruner.DataClass.ShouldBe("daily_email_item");
            (await pruner.PruneAsync(DateTimeOffset.UtcNow.AddDays(-7), Ct)).ShouldBe(1);
        }

        (await CountAsync("select count(*) from notify.digest_item where user_id = @u")).ShouldBe(1, "the one inside the week stays");
    }
}

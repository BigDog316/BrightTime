using System.Collections.Concurrent;
using BrightTime.Abstractions.Security;
using BrightTime.Hosting.Localisation;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Consent;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Notifications;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Notifications.Texts;
using BrightTime.Modules.Platform.Contracts.Messages;
using BrightTime.Seed;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// A reminder by text, on the worker (D188): booked by the notification's delivery for when the
/// text window allows, sent once with no detail but a link, and held back by a STOP, the day's
/// limit, or the county switching texts off. On the seeded Kettle tenant, in a database of its own.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class TextReminderTests(DatabaseFixture database)
{
    private const string DatabaseName = "brighttime_texttest";
    private const string Number = "+15185550142";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class RecordingSmsSender : ISmsSender
    {
        public ConcurrentQueue<SmsMessage> Sent { get; } = new();

        public string Provider => TwilioSmsSender.ProviderName;

        public bool IsConfigured => true;

        public Task<SmsSendResult> SendAsync(SmsMessage message, CancellationToken cancellationToken)
        {
            Sent.Enqueue(message);
            return Task.FromResult(new SmsSendResult(SmsOutcome.Sent, "SM" + Guid.NewGuid().ToString("N")));
        }

        public bool IsSignedByProvider(Uri url, IReadOnlyList<KeyValuePair<string, string>> form, string? signature) => false;
    }

    private sealed class FixedSite : ISiteAddress
    {
        public Task<Uri> BaseUrlAsync(CancellationToken cancellationToken = default) => Task.FromResult(new Uri("https://kettle.example/"));
    }

    /// <summary>A zone in which it's now <paramref name="hour"/> o'clock, give or take the minutes.</summary>
    private static TimeZoneInfo ZoneAt(int hour)
    {
        TimeSpan offset = TimeSpan.FromHours(hour) - DateTimeOffset.UtcNow.TimeOfDay;
        offset = TimeSpan.FromMinutes(Math.Round(offset.TotalMinutes));
        if (offset > TimeSpan.FromHours(14))
        {
            offset -= TimeSpan.FromDays(1);
        }
        else if (offset < TimeSpan.FromHours(-14))
        {
            offset += TimeSpan.FromDays(1);
        }

        return TimeZoneInfo.CreateCustomTimeZone("Test" + hour, offset, "Test", "Test");
    }

    [Fact]
    public async Task A_reminder_is_texted_once_with_only_a_link_and_the_window_a_stop_the_limit_and_the_switch_hold_it()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        (string cs, SeedData data, _) = await KettleDatabase.CreateAsync(database.ConnectionString, DatabaseName, Ct);
        Guid tenant = data.TenantId;
        Guid user = SeedIds.For("user/admin@" + data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).First().Slug + ".example.org");

        string queue = "texts-" + Guid.NewGuid().ToString("N")[..8];
        RecordingSmsSender texts = new();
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
            services.AddSingleton<ISmsSender>(texts);
            services.AddNotificationDelivery();
        });

        // The person's confirmed phone, sealed as Identity seals it, and session reminders by text.
        IFieldCipher cipher = worker.GetRequiredService<IFieldCipher>();
        byte[] phoneHash = await worker.GetRequiredService<IBlindIndexer>().ComputeAsync(new TenantId(tenant), Number, Ct);
        await using NpgsqlConnection db = await Sql.OpenAsync(cs, Ct);
        await Sql.ExecAsync(db, null,
            """
            update identity.app_user set phone_enc = @e, phone_blind_index = @h, phone_confirmed = true, locale = 'es' where id = @u;
            insert into notify.preference (user_id, tenant_id, notification_kind, channel, is_enabled) values (@u, @t, 'session_reminder', 'sms', true);
            insert into platform.feature_flag (tenant_id, key, is_enabled) values (@t, 'notify.texts', true);
            """,
            [("e", (await cipher.EncryptAsync(new TenantId(tenant), Number, Ct))!), ("h", phoneHash), ("u", user), ("t", tenant)]);

        async Task<long> RemindAsync(TimeZoneInfo zone, DateTimeOffset? expires, string? kind = null)
        {
            string dedupe = "text-" + Guid.NewGuid().ToString("N");
            await using AsyncServiceScope scope = worker.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), zone, SharedKernel.Primitives.Locale.English);
            await ActivatorUtilities.CreateInstance<NotificationRequestedHandler>(scope.ServiceProvider).HandleAsync(
                new NotificationRequested(user, kind ?? "session_reminder", "notify.reminder.session",
                    new Dictionary<string, string> { ["listing"] = "Pottery Club", ["at"] = "2026-12-05T20:00:00Z" }, "/listings/pottery-club", dedupe, expires), Ct);
            // The handler books on the default queue; this worker reads its own.
            return await Sql.ScalarAsync<long>(db, null,
                "with moved as (update platform.job set queue = @q where job_type = 'notify.send_text' and queue = 'default' returning 1) select count(*) from moved",
                [("q", queue)]);
        }

        // At noon, with the session two hours off: texted now, in the account's language, with only a link.
        (await RemindAsync(ZoneAt(12), DateTimeOffset.UtcNow.AddHours(2))).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        SmsMessage sent = texts.Sent.ShouldHaveSingleItem();
        sent.To.ShouldBe(Number);
        sent.Body.ShouldStartWith("BrightTime: pronto empieza una sesión");
        sent.Body.ShouldContain("https://kettle.example/listings/pottery-club");
        sent.Body.ShouldNotContain("Pottery Club");
        sent.StatusCallback.ShouldBe(new Uri("https://kettle.example/api/v1/webhooks/sms/twilio/status"));
        (await Sql.ScalarAsync<string>(db, null,
            "select state || ' ' || template_key || ' ' || (provider_ref is not null)::text || ' ' || (address_hash = @h)::text from notify.delivery where user_id = @u",
            [("u", user), ("h", phoneHash)])).ShouldBe("sent sms.session_reminder true true");

        // At eleven at night, with the session in two hours, morning is too late: nothing is booked.
        (await RemindAsync(ZoneAt(23), DateTimeOffset.UtcNow.AddHours(2))).ShouldBe(0);
        // With no end, it waits for eight in the morning.
        (await RemindAsync(ZoneAt(23), expires: null)).ShouldBe(1);
        (await Sql.ScalarAsync<bool>(db, null, "select run_after > now() + interval '8 hours' from platform.job where job_type = 'notify.send_text' and queue = @q and state = 'ready'", [("q", queue)]))
            .ShouldBeTrue();
        await Sql.ExecAsync(db, null, "delete from platform.job where job_type = 'notify.send_text' and queue = @q and state = 'ready'", [("q", queue)]);

        // A kind not wanted by text books nothing.
        (await RemindAsync(ZoneAt(12), null, "deadline_reminder")).ShouldBe(0);

        // The number replied STOP: kept as suppressed, not sent.
        await Sql.ExecAsync(db, null, "insert into notify.suppression_list (tenant_id, channel, address_hash, reason) values (@t, 'sms', @h, 'stop_reply')",
            [("t", tenant), ("h", phoneHash)]);
        (await RemindAsync(ZoneAt(12), null)).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        texts.Sent.Count.ShouldBe(1);
        (await Sql.ScalarAsync<long>(db, null, "select count(*) from notify.delivery where user_id = @u and state = 'suppressed'", [("u", user)])).ShouldBe(1);
        await Sql.ExecAsync(db, null, "delete from notify.suppression_list where address_hash = @h", [("h", phoneHash)]);

        // Five today already: the next waits for tomorrow's reminders, not sent.
        await Sql.ExecAsync(db, null,
            """
            insert into notify.delivery (id, tenant_id, user_id, channel, address_hash, provider, state)
            select gen_random_uuid(), @t, @u, 'sms', @h, 'twilio', 'delivered' from generate_series(1, 4)
            """, [("t", tenant), ("u", user), ("h", phoneHash)]);
        (await RemindAsync(ZoneAt(12), null)).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        texts.Sent.Count.ShouldBe(1);
        (await Sql.ScalarAsync<string>(db, null, "select error_code from notify.delivery where user_id = @u and state = 'cancelled'", [("u", user)])).ShouldBe("daily_limit");

        // Switched off: the phone stays, nothing goes and nothing is recorded.
        await Sql.ExecAsync(db, null,
            "delete from notify.delivery where user_id = @u and state <> 'sent'; update platform.feature_flag set is_enabled = false where tenant_id = @t and key = 'notify.texts'",
            [("u", user), ("t", tenant)]);
        (await RemindAsync(ZoneAt(12), null)).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        texts.Sent.Count.ShouldBe(1);
        (await Sql.ScalarAsync<long>(db, null, "select count(*) from notify.delivery where user_id = @u", [("u", user)])).ShouldBe(1);
    }
}

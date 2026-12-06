using System.Collections.Concurrent;
using BrightTime.Abstractions.Messaging;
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
using BrightTime.Modules.Notifications.Contracts;
using BrightTime.Modules.Notifications.Emails;
using BrightTime.Modules.Notifications.Persistence;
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
/// Notification emails, on the worker (D190): off until a person chooses a kind by email; then
/// sent once in their language, saying what the push says, with a link, why it came and a
/// one-click unsubscribe; and held back by an address never confirmed, the suppression list or
/// the day's limit. A mail server that can't take it now is tried again; one that refuses it isn't.
/// On the seeded Kettle tenant, in a database of its own.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class NotificationEmailTests(DatabaseFixture database)
{
    private const string DatabaseName = "brighttime_emailtest";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class RecordingEmailSender : IEmailSender
    {
        public ConcurrentQueue<EmailMessage> Sent { get; } = new();

        /// <summary>What the server says to the next email: null takes it.</summary>
        public string? Refuse { get; set; }

        public Task<DeliveryReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(message);
            return Task.FromResult(Refuse is { } code ? new DeliveryReceipt(false, null, code) : new DeliveryReceipt(true, "<" + Guid.NewGuid().ToString("N") + "@kettle.example>"));
        }
    }

    private sealed class FixedSite : ISiteAddress
    {
        public Task<Uri> BaseUrlAsync(CancellationToken cancellationToken = default) => Task.FromResult(new Uri("https://kettle.example/"));
    }

    [Fact]
    public async Task A_chosen_kind_is_emailed_once_with_a_link_and_a_way_to_stop_and_nothing_goes_unchosen()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        (string cs, SeedData data, _) = await KettleDatabase.CreateAsync(database.ConnectionString, DatabaseName, Ct);
        Guid tenant = data.TenantId;
        string email = "admin@" + data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).First().Slug + ".example.org";
        Guid user = SeedIds.For("user/" + email);

        string queue = "emails-" + Guid.NewGuid().ToString("N")[..8];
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
        await Sql.ExecAsync(db, null, "update identity.app_user set email_confirmed = true, status = 'active', locale = 'es' where id = @u", [("u", user)]);
        byte[] addressHash = await worker.GetRequiredService<IBlindIndexer>().ComputeAsync(new TenantId(tenant), email, Ct);

        async Task<long> NotifyAsync(string kind = "session_reminder")
        {
            await using AsyncServiceScope scope = worker.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            await ActivatorUtilities.CreateInstance<NotificationRequestedHandler>(scope.ServiceProvider).HandleAsync(
                new NotificationRequested(user, kind, "notify.reminder.session",
                    new Dictionary<string, string> { ["listing"] = "Pottery Club", ["at"] = "2026-12-05T20:00:00Z" }, "/listings/pottery-club",
                    "email-" + Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddHours(2)), Ct);
            // The handler books on the default queue; this worker reads its own.
            return await Sql.ScalarAsync<long>(db, null,
                "with moved as (update platform.job set queue = @q where job_type = 'notify.send_email' and queue = 'default' returning 1) select count(*) from moved",
                [("q", queue)]);
        }

        // What the settings say can't come, and why (D193, D196).
        async Task<string?> HeldAsync()
        {
            await using AsyncServiceScope scope = worker.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            ChannelsHeld? held = await ActivatorUtilities.CreateInstance<NotificationPreferences>(scope.ServiceProvider).HeldAsync(new UserId(user), Ct);
            held?.Channels.ShouldBe([NotificationChannels.Email]);
            return held?.Reason;
        }

        async Task<string> LastDeliveryAsync() => await Sql.ScalarAsync<string>(db, null,
            "select state || ' ' || coalesce(error_code, '-') from notify.delivery where user_id = @u and channel = 'email' order by queued_at desc, id desc limit 1", [("u", user)]);

        // Nobody has chosen email: nothing is booked.
        (await HeldAsync()).ShouldBeNull("a confirmed address, not stopped");
        (await NotifyAsync()).ShouldBe(0);

        // Chosen for session reminders: emailed once, in the account's language, as the push says it.
        await Sql.ExecAsync(db, null,
            "insert into notify.preference (user_id, tenant_id, notification_kind, channel, is_enabled) values (@u, @t, 'session_reminder', 'email', true)",
            [("u", user), ("t", tenant)]);
        (await NotifyAsync("deadline_reminder")).ShouldBe(0, "only the kind chosen");
        (await NotifyAsync()).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        EmailMessage sent = mail.Sent.ShouldHaveSingleItem();
        sent.To.ShouldBe(email);
        sent.Locale.ShouldBe(Locale.Resolve("es"));
        sent.TextBody.ShouldContain("Pottery Club");
        sent.TextBody.ShouldContain("https://kettle.example/listings/pottery-club");
        sent.HtmlBody.ShouldContain("lang=\"es\"");
        sent.HtmlBody.ShouldContain("href=\"https://kettle.example/listings/pottery-club\"");
        sent.Headers!["List-Unsubscribe-Post"].ShouldBe("List-Unsubscribe=One-Click");
        string oneClick = sent.Headers["List-Unsubscribe"];
        oneClick.ShouldStartWith("<https://kettle.example/api/v1/email/unsubscribe?t=");
        string token = Uri.UnescapeDataString(oneClick[(oneClick.IndexOf("?t=", StringComparison.Ordinal) + 3)..^1]);
        sent.HtmlBody.ShouldContain("https://kettle.example/unsubscribe?t=" + Uri.EscapeDataString(token));
        (await Sql.ScalarAsync<string>(db, null,
            "select state || ' ' || template_key || ' ' || (provider_ref is not null)::text || ' ' || (address_hash = @h)::text from notify.delivery where user_id = @u and channel = 'email'",
            [("u", user), ("h", addressHash)])).ShouldBe("sent notify.reminder.session true true");

        // The token stops that kind, for that person, and nothing else.
        await using (AsyncServiceScope scope = worker.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            EmailUnsubscribe links = scope.ServiceProvider.GetRequiredService<EmailUnsubscribe>();
            (await links.ReadAsync(token, Ct)).ShouldBe(new UnsubscribeLink(user, "session_reminder"));
            string[] parts = token.Split('.');
            (await links.ReadAsync($"{parts[0]}.deadline_reminder.{parts[2]}", Ct)).ShouldBeNull("the kind is part of what's signed");
            (await links.ReadAsync($"{Guid.NewGuid():N}.{parts[1]}.{parts[2]}", Ct)).ShouldBeNull("so is the person");
            (await links.ReadAsync($"{parts[0]}.system.{parts[2]}", Ct)).ShouldBeNull("only kinds a person can choose");
            (await links.ReadAsync(token[..^2], Ct)).ShouldBeNull();
            (await links.ReadAsync(null, Ct)).ShouldBeNull();
            (await links.ApplyAsync(token, Ct)).ShouldNotBeNull();
        }

        (await NotifyAsync()).ShouldBe(0, "stopped from the email");

        // Chosen again, but the address was never confirmed: nothing goes and nothing is recorded.
        await Sql.ExecAsync(db, null,
            "update notify.preference set is_enabled = true where user_id = @u and channel = 'email'; update identity.app_user set email_confirmed = false where id = @u",
            [("u", user)]);
        (await HeldAsync()).ShouldBe(ChannelsHeld.EmailUnconfirmed, "the settings say why");
        (await NotifyAsync()).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        mail.Sent.Count.ShouldBe(1);
        (await Sql.ScalarAsync<long>(db, null, "select count(*) from notify.delivery where user_id = @u and channel = 'email'", [("u", user)])).ShouldBe(1);
        await Sql.ExecAsync(db, null, "update identity.app_user set email_confirmed = true where id = @u", [("u", user)]);

        // No address at all: said too.
        await Sql.ExecAsync(db, null, "update identity.app_user set email = null, normalized_email = null where id = @u", [("u", user)]);
        (await HeldAsync()).ShouldBe(ChannelsHeld.NoEmail);
        await Sql.ExecAsync(db, null, "update identity.app_user set email = @e, normalized_email = upper(@e) where id = @u", [("u", user), ("e", email)]);

        // On the suppression list: kept as suppressed, not sent.
        await Sql.ExecAsync(db, null, "insert into notify.suppression_list (tenant_id, channel, address_hash, reason) values (@t, 'email', @h, 'hard_bounce')",
            [("t", tenant), ("h", addressHash)]);
        (await HeldAsync()).ShouldBe(ChannelsHeld.EmailSuppressed, "the settings say the county stopped it");
        (await NotifyAsync()).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        mail.Sent.Count.ShouldBe(1);
        (await LastDeliveryAsync()).ShouldBe("suppressed -");
        await Sql.ExecAsync(db, null, "delete from notify.suppression_list where address_hash = @h", [("h", addressHash)]);

        // Refused for good: failed, and not tried again.
        mail.Refuse = "MailboxUnavailable";
        (await NotifyAsync()).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        mail.Sent.Count.ShouldBe(2);
        (await LastDeliveryAsync()).ShouldBe("failed MailboxUnavailable");

        // The server busy: back to queued, and the job waits to try again.
        mail.Refuse = "ServiceNotAvailable";
        (await NotifyAsync()).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        mail.Sent.Count.ShouldBe(3);
        (await LastDeliveryAsync()).ShouldBe("queued -");
        (await Sql.ScalarAsync<long>(db, null, "select count(*) from platform.job where job_type = 'notify.send_email' and queue = @q and state = 'ready' and attempts = 1", [("q", queue)]))
            .ShouldBe(1);
        await Sql.ExecAsync(db, null, "delete from platform.job where job_type = 'notify.send_email' and queue = @q and state = 'ready'", [("q", queue)]);
        mail.Refuse = null;

        // Twenty today already: the next is cancelled, not sent.
        await Sql.ExecAsync(db, null,
            """
            insert into notify.delivery (id, tenant_id, user_id, channel, address_hash, provider, state)
            select gen_random_uuid(), @t, @u, 'email', @h, 'smtp', 'sent' from generate_series(1, 20)
            """, [("t", tenant), ("u", user), ("h", addressHash)]);
        (await NotifyAsync()).ShouldBe(1);
        await TestHost.DrainAsync(worker, Ct);
        mail.Sent.Count.ShouldBe(3);
        (await Sql.ScalarAsync<string>(db, null, "select error_code from notify.delivery where user_id = @u and channel = 'email' and state = 'cancelled'", [("u", user)]))
            .ShouldBe("daily_limit");
    }
}

using BrightTime.Abstractions.Messaging;
using BrightTime.Hosting.Localisation;
using BrightTime.Hosting.Mail;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Integrations.ApiKeys;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Platform.Clients;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// Partners' API keys running out (D205). The night's sweep tells the organisers who look after
/// keys of each key that's on and runs out within two weeks (today's included), and of each that
/// ran out in the last week, once for each last day: not of one with no last day, one further off,
/// one long run out, or one disabled or revoked. A key works through its last day in the county's
/// time. A key's contact is emailed too (D206), once for each last day, however many nights the
/// sweep books it.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class ApiKeyExpiryTests(DatabaseFixture database)
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Cs => database.ConnectionString;

    [Fact]
    public async Task The_night_tells_the_county_of_keys_that_soon_run_out_and_that_just_have()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        Guid tenant = UuidV7.NewId();
        Guid organiser = UuidV7.NewId();
        Guid admin = UuidV7.NewId();
        Guid family = UuidV7.NewId();
        Guid role = UuidV7.NewId();
        Guid soon = UuidV7.NewId();
        Guid lastDay = UuidV7.NewId();
        Guid lapsed = UuidV7.NewId();
        DateOnly today = SystemClock.Instance.TodayIn(NewYork);
        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            await Sql.SeedTenantAsync(connection, tenant, "keys-" + tenant.ToString("N"));
            await Sql.SeedUserAsync(connection, null, organiser, tenant, "adult");
            await Sql.SeedUserAsync(connection, null, admin, tenant, "adult");
            await Sql.SeedUserAsync(connection, null, family, tenant, "adult");
            await Sql.ExecAsync(connection, null,
                """
                insert into identity.app_role (id, tenant_id, name, normalized_name, concurrency_stamp) values (@r, @t, 'network_organiser', 'NETWORK_ORGANISER', 'c');
                insert into identity.app_role_claim (role_id, claim_type, claim_value) values (@r, 'brighttime:perm', 'api_clients.manage');
                insert into identity.app_user_role (user_id, role_id) values (@o, @r), (@a, @r);
                insert into platform.api_client (id, tenant_id, name, client_id, secret_hash, scopes, is_enabled, revoked_at, expires_on)
                select coalesce(v.id, gen_random_uuid()), @t, v.name, 'bt' || substr(md5(random()::text), 1, 16),
                       case when v.revoked then null else '\x00'::bytea end, array['listings.read'], v.enabled, case when v.revoked then now() end, v.expires
                  from (values (@soon, 'Soon', @in10, true, false),
                               (@lastDay, 'Last day', @today, true, false),
                               (@lapsed, 'Lapsed', @ago3, true, false),
                               (null::uuid, 'Later', @in40, true, false),
                               (null::uuid, 'Long gone', @ago30, true, false),
                               (null::uuid, 'Disabled', @in5, false, false),
                               (null::uuid, 'Revoked', @in5, false, true),
                               (null::uuid, 'Forever', null::date, true, false)) as v(id, name, expires, enabled, revoked);
                """,
                [("r", role), ("t", tenant), ("o", organiser), ("a", admin), ("soon", soon), ("lastDay", lastDay), ("lapsed", lapsed),
                 ("today", today), ("in10", today.AddDays(10)), ("ago3", today.AddDays(-3)), ("in40", today.AddDays(40)),
                 ("ago30", today.AddDays(-30)), ("in5", today.AddDays(5))]);
        }

        await using ServiceProvider worker = Worker(tenant);
        (await SweepAsync(worker, tenant)).ShouldBe((1, 2));
        (await SweepAsync(worker, tenant)).ShouldBe((1, 2), "the same keys are still due");

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        // Each organiser hears of each key once, the second night's carrying the same key; nobody else hears.
        (await Sql.ScalarAsync<long>(check, null,
                """
                select count(distinct payload->>'dedupeKey') from platform.outbox_message
                 where tenant_id = @t and message_type = 'platform.notification.requested' and payload->>'kind' = 'api_key_expiry'
                """, [("t", tenant)]))
            .ShouldBe(6);
        (await Sql.ScalarAsync<string>(check, null,
                """
                select string_agg(distinct (payload->>'titleKey') || ' ' || (payload->'arguments'->>'name'), ', ' order by (payload->>'titleKey') || ' ' || (payload->'arguments'->>'name'))
                  from platform.outbox_message
                 where tenant_id = @t and message_type = 'platform.notification.requested' and payload->>'kind' = 'api_key_expiry'
                """, [("t", tenant)]))
            .ShouldBe("notify.apikey.expiring Last day, notify.apikey.expiring Soon, notify.apikey.lapsed Lapsed");
        (await Sql.ScalarAsync<long>(check, null,
                """
                select count(*) from platform.outbox_message
                 where tenant_id = @t and message_type = 'platform.notification.requested' and payload->>'kind' = 'api_key_expiry'
                   and (payload->>'userId')::uuid not in (@o, @a)
                """, [("t", tenant), ("o", organiser), ("a", admin)]))
            .ShouldBe(0);
        (await Sql.ScalarAsync<long>(check, null,
                "select count(*) from platform.job where tenant_id = @t and job_type = @j and run_after > now()",
                [("t", tenant), ("j", ApiKeyExpirySweepHandler.JobType)]))
            .ShouldBe(1, "the next night is booked once");
        (await Sql.ScalarAsync<bool>(check, null,
                "select pg_get_constraintdef(oid) like '%api_key_expiry%' from pg_constraint where conname = 'ck_notification_kind'", []))
            .ShouldBeTrue();

        // Other modules see a key live through its last day, and not after.
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), NewYork, Locale.English);
        IApiClientDirectory directory = scope.ServiceProvider.GetRequiredService<IApiClientDirectory>();
        (await directory.FindClientAsync(lastDay, Ct)).ShouldNotBeNull().IsLive.ShouldBeTrue();
        ApiClientSummary gone = (await directory.FindClientAsync(lapsed, Ct)).ShouldNotBeNull();
        gone.IsLive.ShouldBeFalse();
        gone.IsOn.ShouldBeTrue();
        gone.ExpiresOn.ShouldBe(today.AddDays(-3));
    }

    [Fact]
    public async Task A_keys_contact_is_emailed_once_for_each_last_day()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        Guid tenant = UuidV7.NewId();
        Guid soon = UuidV7.NewId();
        Guid lapsed = UuidV7.NewId();
        string queue = "keys-" + tenant.ToString("N")[..8];
        DateOnly today = SystemClock.Instance.TodayIn(NewYork);
        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            await Sql.SeedTenantAsync(connection, tenant, "keys-" + tenant.ToString("N"));
            await Sql.ExecAsync(connection, null,
                """
                insert into platform.api_client (id, tenant_id, name, client_id, secret_hash, scopes, is_enabled, expires_on, contact_email)
                select coalesce(v.id, gen_random_uuid()), @t, v.name, 'bt' || substr(md5(random()::text), 1, 16), '\x00'::bytea,
                       array['listings.read'], v.enabled, v.expires, v.contact
                  from (values (@soon, 'Library <finder>', @in10, true, 'dev@library.example.org'),
                               (@lapsed, 'Parks & trails', @ago3, true, 'apps@parks.example.org'),
                               (null::uuid, 'No contact', @in10, true, null::text),
                               (null::uuid, 'Disabled', @in10, false, 'off@example.org')) as v(id, name, expires, enabled, contact);
                """,
                [("t", tenant), ("soon", soon), ("lapsed", lapsed), ("in10", today.AddDays(10)), ("ago3", today.AddDays(-3))]);
        }

        RecordingMail mail = new();
        await using ServiceProvider worker = Worker(tenant, mail);
        async Task NightAsync()
        {
            await SweepAsync(worker, tenant);
            await using NpgsqlConnection c = await Sql.OpenAsync(Cs, Ct);
            await Sql.ExecAsync(c, null, "update platform.job set queue = @q where tenant_id = @t and job_type = @j and state = 'ready'",
                [("q", queue), ("t", tenant), ("j", ApiKeyExpiryMail.JobType)]);
            await worker.GetRequiredService<JobRunner>().DrainAsync(Ct);
        }

        await NightAsync();
        await NightAsync();
        mail.Sent.Count.ShouldBe(2, "one each, the second night sending nothing");

        EmailMessage warned = mail.Sent.Single(m => m.To == "dev@library.example.org");
        string clientId = await ScalarAsync<string>("select client_id::text from platform.api_client where id = @id", soon);
        warned.Subject.ShouldContain("stops after");
        warned.Subject.ShouldContain("Kettle County, New York");
        warned.TextBody.ShouldContain(clientId);
        warned.TextBody.ShouldContain("Library <finder>");
        warned.HtmlBody.ShouldContain("Library &lt;finder&gt;");
        warned.TextBody.ShouldNotContain("email.api_key");
        warned.TextBody.ShouldContain("Your key stays the same.");
        EmailMessage told = mail.Sent.Single(m => m.To == "apps@parks.example.org");
        told.Subject.ShouldContain("has stopped");
        told.HtmlBody.ShouldContain("Parks &amp; trails");

        (await ScalarAsync<string>("select to_char(contact_warned_for, 'YYYY-MM-DD') from platform.api_client where id = @id", soon))
            .ShouldBe(today.AddDays(10).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        (await ScalarAsync<string>("select to_char(contact_lapsed_for, 'YYYY-MM-DD') from platform.api_client where id = @id", lapsed))
            .ShouldBe(today.AddDays(-3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

        // A new last day is a new warning.
        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            await Sql.ExecAsync(connection, null, "update platform.api_client set expires_on = @d where id = @id", [("d", today.AddDays(12)), ("id", soon)]);
        }

        await NightAsync();
        mail.Sent.Count(m => m.To == "dev@library.example.org").ShouldBe(2);
        mail.Sent.Count.ShouldBe(3);

        // The letter answers only for the key's own day and a notice that fits it.
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), NewYork, Locale.English);
        IApiKeyLetters letters = scope.ServiceProvider.GetRequiredService<IApiKeyLetters>();
        (await letters.LetterAsync(soon, today.AddDays(10), ApiKeyExpiryMail.Expiring, Ct)).ShouldBeNull("no longer its last day");
        (await letters.LetterAsync(soon, today.AddDays(12), ApiKeyExpiryMail.Lapsed, Ct)).ShouldBeNull("it hasn't passed");
        (await letters.LetterAsync(soon, today.AddDays(12), ApiKeyExpiryMail.Expiring, Ct)).ShouldBeNull("told already");
    }

    [Fact]
    public void A_key_stops_at_the_start_of_the_next_day_in_the_county() =>
        ApiClients.StopsAt(new DateOnly(2026, 12, 9), NewYork).ShouldBe(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.Zero));

    [Fact]
    public void The_sweep_asks_for_the_permission_that_manages_keys() =>
        ApiKeyExpirySweepHandler.ManagePermission.ShouldBe(Permissions.ApiClients.Manage);

    [Theory]
    [InlineData(null, false)]
    [InlineData(1, false)]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    public void A_key_works_through_its_last_day(int? lastDayFromToday, bool runOut)
    {
        DateOnly today = new(2026, 12, 9);
        ApiClients.HasRunOut(lastDayFromToday is { } d ? today.AddDays(d) : null, today).ShouldBe(runOut);
    }

    [Fact]
    public void The_next_night_is_twenty_past_midnight_in_the_county()
    {
        // 23:00 in New York on 9 December is 04:00 UTC on the 10th; the next run is 00:20 on the 10th, 05:20 UTC.
        ApiKeyExpirySweepHandler.NextRun(new DateTimeOffset(2026, 12, 10, 4, 0, 0, TimeSpan.Zero), NewYork)
            .ShouldBe(new DateTimeOffset(2026, 12, 10, 5, 20, 0, TimeSpan.Zero));
        ApiKeyExpirySweepHandler.NextRun(new DateTimeOffset(2026, 12, 10, 5, 20, 0, TimeSpan.Zero), NewYork)
            .ShouldBe(new DateTimeOffset(2026, 12, 11, 5, 20, 0, TimeSpan.Zero));
    }

    private static async Task<(int Lapsed, int Expiring)> SweepAsync(ServiceProvider worker, Guid tenant)
    {
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
        return await scope.ServiceProvider.GetRequiredService<ApiKeyExpirySweepHandler>().SweepAsync(bookNext: true, Ct);
    }

    private async Task<T> ScalarAsync<T>(string sql, Guid id)
    {
        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        return await Sql.ScalarAsync<T>(connection, null, sql, [("id", id)]);
    }

    private ServiceProvider Worker(Guid tenant, RecordingMail? mail = null) =>
        TestHost.Worker(Cs, "keys-" + tenant.ToString("N")[..8], services =>
        {
            if (mail is not null)
            {
                services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
                services.AddBrightTimeText(hasDatabase: true);
                services.AddSingleton<IEmailSender>(mail);
                services.AddScoped<IApiKeyLetters>(sp => sp.GetRequiredService<ApiClients>());
                services.AddJobHandler<ApiKeyExpiryMailHandler>();
            }

            string jobs = TestHost.As(Cs, TestHost.JobsLogin);
            services.AddScoped(sp => new AuditTrail(
                sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>(), sp.GetRequiredService<NpgsqlDataSource>()));
            services.AddBrightTimeDbContext<IdentityDbContext>(jobs, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
            services.AddBrightTimeDbContext<IntegrationsDbContext>(jobs, IntegrationsDbContext.SchemaName, IntegrationsDbContext.MigrationsHistoryTable);
            services.AddScoped<IIdentityQueries, IdentityQueries>();
            services.AddScoped<ApiClients>();
            services.AddScoped<IApiClientDirectory>(sp => sp.GetRequiredService<ApiClients>());
            services.AddJobHandler<ApiKeyExpirySweepHandler>();
        });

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

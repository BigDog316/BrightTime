using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Integrations;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// District connections (D158). Nothing can be made while the county's flag is off. A connection
/// is made switched off; switching it on needs the agreement's reference, the day it was signed,
/// an agreement that hasn't run out, a purpose and fields, and someone other than whoever last
/// changed it. A change while it's on switches it off. The schema holds the same rules, so a
/// write that skips the service can't switch one on either. The night's sweep switches off a
/// connection whose agreement has run out and tells the organisers who look after connections,
/// and warns of one that soon will.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class DistrictConnectionTests(DatabaseFixture database)
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Cs => database.ConnectionString;

    [Fact]
    public async Task A_connection_needs_the_county_switch_an_agreement_and_a_second_person()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        Guid tenant = UuidV7.NewId();
        Guid district = UuidV7.NewId();
        UserId alex = new(UuidV7.NewId());
        UserId sam = new(UuidV7.NewId());
        DateOnly today = SystemClock.Instance.TodayIn(NewYork);
        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            await Sql.SeedTenantAsync(connection, tenant, "districts-" + tenant.ToString("N"));
            await Sql.ExecAsync(connection, null,
                "insert into platform.school_district (id, tenant_id, name) values (@d, @t, 'Kettle Central School District')",
                [("d", district), ("t", tenant)]);
        }

        await using ServiceProvider worker = Worker(tenant);
        DistrictConnectionInput draft = new(DistrictProviders.OneRoster, district, "Kettle Central rosters", "https://roster.kcsd.example.org/ims/oneroster",
            null, null, null, null, null);

        // Off for the county: nothing can be made.
        await using (AsyncServiceScope scope = Scope(worker, tenant, alex))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            (await store.IsOnAsync(Ct)).ShouldBeFalse();
            (await store.CreateAsync(draft, alex, Ct)).Error!.Code.ShouldBe("district.off");
        }

        await SetFlagAsync(tenant, true);
        Guid id;
        await using (AsyncServiceScope scope = Scope(worker, tenant, alex))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            Result<DistrictConnectionView> made = await store.CreateAsync(draft, alex, Ct);
            made.IsSuccess.ShouldBeTrue(made.Error?.Message);
            id = made.Value.Id;
            made.Value.IsEnabled.ShouldBeFalse();
            made.Value.DistrictName.ShouldBe("Kettle Central School District");
            made.Value.StillNeeds.ShouldBe([DistrictReadiness.Reference, DistrictReadiness.SignedOn, DistrictReadiness.Purpose, DistrictReadiness.Elements, DistrictReadiness.Contact]);
            (await store.CreateAsync(draft with { Name = "Again" }, alex, Ct)).Error!.Code.ShouldBe("district.duplicate");

            // What it's given is checked.
            (await store.CreateAsync(draft with { BaseUrl = "https://user:secret@roster.example.org" }, alex, Ct)).Error!.Code.ShouldBe("district.address");
            (await store.CreateAsync(draft with { BaseUrl = "http://roster.example.org" }, alex, Ct)).Error!.Code.ShouldBe("district.address");
            (await store.CreateAsync(draft with { Provider = DistrictProviders.CsvSftp, BaseUrl = "https://files.example.org" }, alex, Ct)).Error!.Code
                .ShouldBe("district.address_sftp");
            (await store.CreateAsync(draft with { DistrictId = Guid.NewGuid() }, alex, Ct)).Error!.Code.ShouldBe("district.district");
            (await store.CreateAsync(draft with { DataElements = ["student_id", "ssn"] }, alex, Ct)).Error!.Code.ShouldBe("district.elements");
            (await store.CreateAsync(draft with { Purpose = "Too short." }, alex, Ct)).Error!.Code.ShouldBe("district.purpose");
            (await store.CreateAsync(draft with { AgreementSignedOn = today.AddDays(1) }, alex, Ct)).Error!.Code.ShouldBe("district.signed");
            (await store.CreateAsync(draft with { AgreementSignedOn = today, AgreementExpiresOn = today }, alex, Ct)).Error!.Code.ShouldBe("district.expires");
            (await store.CreateAsync(draft with { PrivacyContactName = "Pat Reyes" }, alex, Ct)).Error!.Code.ShouldBe("district.contact");
            (await store.CreateAsync(draft with { PrivacyContactName = "Pat Reyes", PrivacyContactEmail = "pat at kcsd" }, alex, Ct)).Error!.Code.ShouldBe("district.contact");
        }

        // Without an agreement, nobody can switch it on.
        await using (AsyncServiceScope scope = Scope(worker, tenant, sam))
        {
            (await scope.ServiceProvider.GetRequiredService<DistrictConnections>().EnableAsync(id, sam, Ct)).Error!.Code.ShouldBe("district.not_ready");
        }

        DistrictConnectionInput agreed = draft with
        {
            Purpose = "Matching enrolled students to the county's free after-school places by school and grade.",
            DataElements = ["grade", "student_id", "school"],
            AgreementReference = "KCSD-DPA-2026-04",
            AgreementSignedOn = today.AddDays(-30),
            AgreementExpiresOn = today.AddYears(1),
            PrivacyContactName = "Pat Reyes",
            PrivacyContactEmail = "privacy@kcsd.example.org",
        };
        await using (AsyncServiceScope scope = Scope(worker, tenant, alex))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            (await store.SaveAsync(id, agreed, alex, Ct)).IsSuccess.ShouldBeTrue();
            DistrictConnectionView saved = (await store.FindAsync(id, Ct))!;
            saved.DataElements.ShouldBe(["student_id", "grade", "school"], "kept in the list's order");
            saved.StillNeeds.ShouldBeEmpty();

            // Whoever made the last change can't switch it on.
            (await store.EnableAsync(id, alex, Ct)).Error!.Code.ShouldBe("district.own");
        }

        await using (AsyncServiceScope scope = Scope(worker, tenant, sam))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            (await store.EnableAsync(id, sam, Ct)).IsSuccess.ShouldBeTrue();
            (await store.EnableAsync(id, sam, Ct)).Error!.Code.ShouldBe("district.already_on");
            DistrictConnectionView on = (await store.FindAsync(id, Ct))!;
            on.IsEnabled.ShouldBeTrue();
            on.EnabledBy.ShouldBe(sam.Value);

            // Saved as it was, nothing changes; changed, it's off until someone else looks again.
            (await store.SaveAsync(id, agreed, sam, Ct)).IsSuccess.ShouldBeTrue();
            (await store.FindAsync(id, Ct))!.IsEnabled.ShouldBeTrue();

            // A new privacy contact alone (D165) leaves it on, and doesn't make sam its last changer.
            (await store.SaveAsync(id, agreed with { PrivacyContactName = "Lee Okafor", PrivacyContactEmail = "lee.okafor@kcsd.example.org" }, sam, Ct))
                .IsSuccess.ShouldBeTrue();
            DistrictConnectionView recontacted = (await store.FindAsync(id, Ct))!;
            recontacted.IsEnabled.ShouldBeTrue();
            recontacted.PrivacyContactEmail.ShouldBe("lee.okafor@kcsd.example.org");
            recontacted.UpdatedBy.ShouldBe(alex.Value);
            agreed = agreed with { PrivacyContactName = "Lee Okafor", PrivacyContactEmail = "lee.okafor@kcsd.example.org" };
            (await store.SaveAsync(id, agreed with { DataElements = ["student_id", "grade", "school", "date_of_birth"] }, sam, Ct)).IsSuccess.ShouldBeTrue();
            DistrictConnectionView changed = (await store.FindAsync(id, Ct))!;
            changed.IsEnabled.ShouldBeFalse();
            changed.SwitchedOffReason.ShouldBe(DistrictSwitchedOff.Changed);
            changed.UpdatedBy.ShouldBe(sam.Value);
            (await store.EnableAsync(id, sam, Ct)).Error!.Code.ShouldBe("district.own");
        }

        await using (AsyncServiceScope scope = Scope(worker, tenant, alex))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            (await store.EnableAsync(id, alex, Ct)).IsSuccess.ShouldBeTrue();
            (await store.DisableAsync(id, alex, Ct)).IsSuccess.ShouldBeTrue();
            (await store.DisableAsync(id, alex, Ct)).IsSuccess.ShouldBeTrue("switching off what's off is fine");
            (await store.FindAsync(id, Ct))!.SwitchedOffReason.ShouldBe(DistrictSwitchedOff.Organiser);

            // Turning the county's switch off switches every connection off.
            (await store.EnableAsync(id, alex, Ct)).IsSuccess.ShouldBeTrue("alex didn't make the last change");
            (await store.SwitchAllOffAsync(alex, Ct)).ShouldBe(1);
            (await store.FindAsync(id, Ct))!.IsEnabled.ShouldBeFalse();
            (await store.DisableAsync(Guid.NewGuid(), alex, Ct)).Error!.Code.ShouldBe("district.not_found");
        }

        // Off again, nothing can be changed or switched on, but switching off still works.
        await SetFlagAsync(tenant, false);
        await using (AsyncServiceScope scope = Scope(worker, tenant, sam))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            (await store.SaveAsync(id, agreed, sam, Ct)).Error!.Code.ShouldBe("district.off");
            (await store.EnableAsync(id, sam, Ct)).Error!.Code.ShouldBe("district.off");
            (await store.DisableAsync(id, sam, Ct)).IsSuccess.ShouldBeTrue();
        }

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<string>(check, null,
                """
                select string_agg(action, ',' order by occurred_at, action) from platform.audit_event
                 where tenant_id = @t and subject_kind = 'district_connection'
                """, [("t", tenant)]))
            .ShouldBe(string.Join(',',
                DistrictConnections.Created, DistrictConnections.Changed, DistrictConnections.Enabled, DistrictConnections.Changed, DistrictConnections.Changed,
                DistrictConnections.Enabled, DistrictConnections.Disabled, DistrictConnections.Enabled, DistrictConnections.Disabled));
    }

    [Fact]
    public async Task The_schema_wont_switch_one_on_without_an_agreement_or_by_whoever_changed_it()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        Guid tenant = UuidV7.NewId();
        Guid alex = UuidV7.NewId();
        Guid sam = UuidV7.NewId();
        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        await Sql.SeedTenantAsync(connection, tenant, "districts-" + tenant.ToString("N"));

        async Task<string?> RefusedAsync(string provider, string? reference, DateOnly? expires, Guid enabledBy, bool contact = true)
        {
            try
            {
                await Sql.ExecAsync(connection, null,
                    """
                    insert into integration.district_connection (id, tenant_id, provider, display_name, purpose, data_elements, dpa_reference, dpa_signed_on,
                                                                 dpa_expires_on, is_enabled, enabled_at, enabled_by, updated_by, privacy_contact_name, privacy_contact_email)
                    values (gen_random_uuid(), @t, @p, 'Written straight in', 'Matching enrolled students to free places by school.', array['grade'],
                            @r, current_date - 10, @e, true, now(), @eb, @ub, @cn, @ce)
                    """,
                    [("t", tenant), ("p", provider), ("r", (object?)reference ?? DBNull.Value), ("e", (object?)expires ?? DBNull.Value), ("eb", enabledBy), ("ub", alex),
                     ("cn", contact ? "Pat Reyes" : DBNull.Value), ("ce", contact ? "privacy@kcsd.example.org" : DBNull.Value)]);
                return null;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
            {
                return ex.ConstraintName;
            }
        }

        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        (await RefusedAsync("oneroster", null, null, sam)).ShouldBe("ck_district_enabled_needs_dpa");
        (await RefusedAsync("oneroster", "DPA-1", today.AddDays(-1), sam)).ShouldBe("ck_district_enabled_needs_dpa");
        (await RefusedAsync("oneroster", "DPA-1", null, alex)).ShouldBe("ck_district_enabled_by_another");
        (await RefusedAsync("edfi", "DPA-1", today.AddDays(30), sam, contact: false)).ShouldBe("ck_district_enabled_needs_contact");
        (await RefusedAsync("oneroster", "DPA-1", today.AddDays(30), sam)).ShouldBeNull();
    }

    [Fact]
    public async Task The_night_switches_off_a_lapsed_agreement_and_warns_of_one_running_out()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        Guid tenant = UuidV7.NewId();
        Guid organiser = UuidV7.NewId();
        Guid admin = UuidV7.NewId();
        Guid role = UuidV7.NewId();
        Guid lapsing = UuidV7.NewId();
        Guid soon = UuidV7.NewId();
        Guid later = UuidV7.NewId();
        Guid off = UuidV7.NewId();
        Guid alex = UuidV7.NewId();
        Guid sam = UuidV7.NewId();
        DateOnly today = SystemClock.Instance.TodayIn(NewYork);
        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            await Sql.SeedTenantAsync(connection, tenant, "districts-" + tenant.ToString("N"));
            await Sql.SeedUserAsync(connection, null, organiser, tenant, "adult");
            await Sql.SeedUserAsync(connection, null, admin, tenant, "adult");
            await Sql.ExecAsync(connection, null,
                """
                insert into identity.app_role (id, tenant_id, name, normalized_name, concurrency_stamp) values (@r, @t, 'network_organiser', 'NETWORK_ORGANISER', 'c');
                insert into identity.app_role_claim (role_id, claim_type, claim_value) values (@r, 'brighttime:perm', 'district_connection.configure');
                insert into identity.app_user_role (user_id, role_id) values (@o, @r), (@a, @r);
                insert into integration.district_connection (id, tenant_id, provider, display_name, purpose, data_elements, dpa_reference, dpa_signed_on,
                                                             dpa_expires_on, is_enabled, enabled_at, enabled_by, created_by, updated_by, privacy_contact_name, privacy_contact_email)
                select v.id, @t, v.provider, v.name, 'Matching enrolled students to free places by school.', array['grade'], 'DPA-' || v.name,
                       @signed, v.expires, v.enabled, case when v.enabled then now() end, case when v.enabled then @sam end, @alex, @alex,
                       'Pat Reyes', 'privacy@kcsd.example.org'
                  from (values (@lapsing, 'oneroster', 'Lapsing', @in2, true),
                               (@soon, 'edfi', 'Soon', @in10, true),
                               (@later, 'clever', 'Later', @in90, true),
                               (@off, 'classlink', 'Off', @in10, false)) as v(id, provider, name, expires, enabled);
                """,
                [("r", role), ("t", tenant), ("o", organiser), ("a", admin), ("alex", alex), ("sam", sam), ("signed", today.AddDays(-300)),
                 ("lapsing", lapsing), ("soon", soon), ("later", later), ("off", off),
                 ("in2", today.AddDays(2)), ("in10", today.AddDays(10)), ("in90", today.AddDays(90))]);
        }

        // The sweep runs two days on, when the first agreement has run out: the schema wouldn't let one be written
        // already run out and on, and judges by its own date, which can be a day ahead of the county's in the evening.
        await using ServiceProvider worker = Worker(tenant, new FixedClock(DateTimeOffset.UtcNow.AddDays(2)));
        (await SweepAsync(worker, tenant)).ShouldBe((1, 1));
        (await SweepAsync(worker, tenant)).ShouldBe((0, 1), "the warning is for the same date, so it's told once");

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<string>(check, null,
                "select is_enabled::text || ':' || coalesce(switched_off_reason, '-') from integration.district_connection where id = @id", [("id", lapsing)]))
            .ShouldBe("false:agreement_lapsed");
        (await Sql.ScalarAsync<long>(check, null, "select count(*) from integration.district_connection where tenant_id = @t and is_enabled", [("t", tenant)]))
            .ShouldBe(2);
        (await Sql.ScalarAsync<long>(check, null,
                "select count(*) from platform.audit_event where tenant_id = @t and action = @a and @id = any(subject_ids)",
                [("t", tenant), ("a", DistrictConnections.Lapsed), ("id", lapsing)]))
            .ShouldBe(1);

        // Each organiser hears of each, once: the second night's warning carries the same key.
        (await Sql.ScalarAsync<long>(check, null,
                """
                select count(distinct payload->>'dedupeKey') from platform.outbox_message
                 where tenant_id = @t and message_type = 'platform.notification.requested' and payload->>'kind' = 'district_agreement'
                """, [("t", tenant)]))
            .ShouldBe(4);
        (await Sql.ScalarAsync<long>(check, null,
                "select count(*) from platform.job where tenant_id = @t and job_type = @j and run_after > now()",
                [("t", tenant), ("j", DistrictAgreementSweepHandler.JobType)]))
            .ShouldBe(1, "the next night is booked once");
    }

    [Theory]
    [InlineData("https://roster.example.org/ims/oneroster/v1p1", DistrictProviders.OneRoster, true)]
    [InlineData("https://roster.example.org/?key=abc", DistrictProviders.OneRoster, false)]
    [InlineData("https://user@roster.example.org", DistrictProviders.EdFi, false)]
    [InlineData("http://roster.example.org", DistrictProviders.EdFi, false)]
    [InlineData("sftp://files.example.org/roster", DistrictProviders.CsvSftp, true)]
    [InlineData("sftp://files.example.org/roster", DistrictProviders.OneRoster, false)]
    [InlineData("roster.example.org", DistrictProviders.OneRoster, false)]
    public void An_address_never_carries_a_secret(string address, string provider, bool acceptable) =>
        DistrictConnections.AcceptableAddress(address, provider).ShouldBe(acceptable);

    private async Task SetFlagAsync(Guid tenant, bool on)
    {
        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        await Sql.ExecAsync(connection, null,
            """
            insert into platform.feature_flag (tenant_id, key, is_enabled) values (@t, 'integrations.district_connections', @on)
            on conflict (tenant_id, key) do update set is_enabled = excluded.is_enabled
            """, [("t", tenant), ("on", on)]);
    }

    private static async Task<(int Lapsed, int Warned)> SweepAsync(ServiceProvider worker, Guid tenant)
    {
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
        return await scope.ServiceProvider.GetRequiredService<DistrictAgreementSweepHandler>().SweepAsync(bookNext: true, Ct);
    }

    private static AsyncServiceScope Scope(ServiceProvider worker, Guid tenant, UserId actor)
    {
        AsyncServiceScope scope = worker.CreateAsyncScope();
        TenantContext context = scope.ServiceProvider.GetRequiredService<TenantContext>();
        context.SetTenant(new TenantId(tenant), NewYork, Locale.English);
        context.SetActor(actor, ActorKind.User);
        return scope;
    }

    private ServiceProvider Worker(Guid tenant, IClock? clock = null) =>
        TestHost.Worker(Cs, "districts-" + tenant.ToString("N")[..8], services =>
        {
            string jobs = TestHost.As(Cs, TestHost.JobsLogin);
            if (clock is not null)
            {
                services.AddSingleton(clock);
            }

            services.AddScoped(sp => new AuditTrail(
                sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>(), sp.GetRequiredService<NpgsqlDataSource>()));
            services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
            services.AddBrightTimeDbContext<IdentityDbContext>(jobs, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
            services.AddBrightTimeDbContext<IntegrationsDbContext>(jobs, IntegrationsDbContext.SchemaName, IntegrationsDbContext.MigrationsHistoryTable);
            services.AddScoped<IIdentityQueries, IdentityQueries>();
            services.AddScoped<DistrictConnections>();
            services.AddFieldEncryption(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), development: true);
            services.AddBrightTimeDbContext<BrightTime.Modules.Enrollment.Persistence.EnrollmentDbContext>(jobs,
                BrightTime.Modules.Enrollment.Persistence.EnrollmentDbContext.SchemaName, BrightTime.Modules.Enrollment.Persistence.EnrollmentDbContext.MigrationsHistoryTable);
            services.AddScoped<BrightTime.Modules.Enrollment.Contracts.IRosterMatching, BrightTime.Modules.Enrollment.Family.RosterMatching>();
            services.AddScoped<DistrictDataRetention>();
            services.AddJobHandler<DistrictAgreementSweepHandler>();
        });
}

using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Enrollment.Roster;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Integrations.Contracts;
using BrightTime.Modules.Integrations.Incidents;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// The register of security incidents (D165). An incident's districts each need a privacy contact,
/// and the clock is the county's pack's: seven days in New York. A notice is never approved by
/// whoever wrote it, in the service or the schema. Approving a districts' notice books an email to
/// each district not yet told; approving a families' notice tells the households of the students
/// the incident's connections matched, once each, and books an email to each. Reminders go to the
/// register's keepers while a district isn't told, and an incident closes only once all are.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class SecurityIncidentTests(DatabaseFixture database)
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Cs => database.ConnectionString;

    [Fact]
    public async Task An_incident_is_told_to_its_districts_and_their_students_families_by_two_people()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync();
        await using ServiceProvider worker = Worker(w.Tenant);
        UserId alex = new(w.Alex);
        UserId sam = new(w.Sam);
        DateTimeOffset discovered = DateTimeOffset.UtcNow.AddHours(-3);
        IncidentInput what = new("Roster export left readable",
            "A roster export was readable by anyone with its link for two days before it was found and removed.",
            ["names", "school"], discovered, discovered.AddDays(-2), discovered);

        Guid id;
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, alex))
        {
            SecurityIncidents store = scope.ServiceProvider.GetRequiredService<SecurityIncidents>();
            (await store.OpenAsync(what, [w.NoContact], alex, Ct)).Error!.Code.ShouldBe("incident.no_contact");
            (await store.OpenAsync(what with { Title = "x" }, [w.Connection], alex, Ct)).Error!.Code.ShouldBe("incident.title");
            (await store.OpenAsync(what with { DiscoveredAt = DateTimeOffset.UtcNow.AddDays(1) }, [w.Connection], alex, Ct)).Error!.Code.ShouldBe("incident.discovered");
            (await store.ListAsync(cancellationToken: Ct)).ShouldBeEmpty("a refused incident keeps nothing");

            Result<Guid> opened = await store.OpenAsync(what, [w.Connection], alex, Ct);
            opened.IsSuccess.ShouldBeTrue(opened.Error?.Message);
            id = opened.Value;
            IncidentView view = (await store.FindAsync(id, Ct))!;
            view.NotifyWithinDays.ShouldBe(IncidentClock.NewYorkDays);
            view.NotifyBy.ShouldBe(view.DiscoveredAt.AddDays(7));
            view.Districts.Single().ContactEmail.ShouldBe("privacy@kcsd.example.org");
            view.Late.ShouldBeFalse();

            (await store.SaveAsync(id, what with { DiscoveredAt = discovered.AddHours(1) }, alex, Ct)).Error!.Code.ShouldBe("incident.discovered_later");
            (await store.DraftNoticeAsync(id, new IncidentNoticeInput("families", "Too short", "everyone"), alex, Ct)).Error!.Code.ShouldBe("incident.body");
            (await store.DraftNoticeAsync(id, new IncidentNoticeInput("families", Words, "organisations"), alex, Ct)).Error!.Code.ShouldBe("incident.organisations");
            (await store.CloseAsync(id, "Nothing came of it.", alex, Ct)).Error!.Code.ShouldBe("incident.districts_untold");
        }

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<long>(check, null,
                "select count(*) from platform.job where tenant_id = @t and job_type = @j", [("t", w.Tenant), ("j", IncidentDeadlineHandler.JobType)]))
            .ShouldBe(2, "a reminder the day before and one at the deadline");

        // Alex drafts the districts' notice; only someone else can approve it.
        Guid districtsNotice;
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, alex))
        {
            SecurityIncidents store = scope.ServiceProvider.GetRequiredService<SecurityIncidents>();
            districtsNotice = (await store.DraftNoticeAsync(id, new IncidentNoticeInput("districts", Words), alex, Ct)).Value;
            (await store.ApproveNoticeAsync(districtsNotice, alex, Ct)).Error!.Code.ShouldBe("incident.own_draft");
        }

        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, sam))
        {
            SecurityIncidents store = scope.ServiceProvider.GetRequiredService<SecurityIncidents>();
            (await store.ApproveNoticeAsync(districtsNotice, sam, Ct)).IsSuccess.ShouldBeTrue();
            (await store.ApproveNoticeAsync(districtsNotice, sam, Ct)).Error!.Code.ShouldBe("incident.notice_approved");
        }

        (await Sql.ScalarAsync<long>(check, null,
                "select count(*) from platform.job where tenant_id = @t and job_type = @j and payload->>'connectionId' = @c",
                [("t", w.Tenant), ("j", IncidentDistrictMail.JobType), ("c", w.Connection.ToString())]))
            .ShouldBe(1);

        // The host's mail job reads the letter, sends it, and records the district told: once.
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, null))
        {
            IIncidentNotices notices = scope.ServiceProvider.GetRequiredService<IIncidentNotices>();
            IncidentDistrictLetter letter = (await notices.DistrictLetterAsync(districtsNotice, w.Connection, Ct))!;
            letter.To.ShouldBe("privacy@kcsd.example.org");
            letter.DataElements.ShouldBe(["names", "school"]);
            letter.Body.ShouldBe(Words);
            await notices.MarkDistrictEmailedAsync(districtsNotice, w.Connection, Ct);
            (await notices.DistrictLetterAsync(districtsNotice, w.Connection, Ct)).ShouldBeNull("the district has been told");
        }

        // Sam drafts the families' notice for the district's students; Alex approves it, and the worker sends it.
        Guid familiesNotice;
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, sam))
        {
            familiesNotice = (await scope.ServiceProvider.GetRequiredService<SecurityIncidents>()
                .DraftNoticeAsync(id, new IncidentNoticeInput("families", Words, "district_students"), sam, Ct)).Value;
        }

        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, alex))
        {
            (await scope.ServiceProvider.GetRequiredService<SecurityIncidents>().ApproveNoticeAsync(familiesNotice, alex, Ct)).IsSuccess.ShouldBeTrue();
        }

        await SendFamiliesAsync(worker, w.Tenant, familiesNotice);
        await SendFamiliesAsync(worker, w.Tenant, familiesNotice);
        (await Sql.ScalarAsync<string>(check, null,
                "select string_agg(user_id::text, ',' order by user_id) from integration.security_incident_recipient where notice_id = @n", [("n", familiesNotice)]))
            .ShouldBe(string.Join(',', new[] { w.Parent, w.Teen }.Order().Select(g => g.ToString())), "the student's household, once each; not other families");
        (await Sql.ScalarAsync<long>(check, null,
                """
                select count(*) from platform.outbox_message
                 where tenant_id = @t and message_type = 'platform.notification.requested' and payload->>'kind' = 'security_notice'
                """, [("t", w.Tenant)]))
            .ShouldBe(2);
        (await Sql.ScalarAsync<long>(check, null,
                "select count(*) from platform.job where tenant_id = @t and job_type = @j", [("t", w.Tenant), ("j", IncidentFamilyMail.JobType)]))
            .ShouldBe(2);

        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, new UserId(w.Parent)))
        {
            SecurityIncidents store = scope.ServiceProvider.GetRequiredService<SecurityIncidents>();
            SecurityNoticeItem notice = (await store.NoticesForAsync(new UserId(w.Parent), Ct)).Single();
            notice.Title.ShouldBe("Roster export left readable");
            notice.Body.ShouldBe(Words);
            (await store.NoticesForAsync(new UserId(w.OtherParent), Ct)).ShouldBeEmpty();
            IncidentView sent = (await store.FindAsync(id, Ct))!;
            sent.Notices.Single(n => n.Id == familiesNotice).Recipients.ShouldBe(2);
            sent.Districts.Single().NotifiedHow.ShouldBe("email");
        }

        // All told, it closes; closed, it can't be changed.
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, sam))
        {
            SecurityIncidents store = scope.ServiceProvider.GetRequiredService<SecurityIncidents>();
            (await store.CloseAsync(id, "The link was removed and no one else had opened it.", sam, Ct)).IsSuccess.ShouldBeTrue();
            (await store.SaveAsync(id, what, sam, Ct)).Error!.Code.ShouldBe("incident.closed");
        }

        (await Sql.ScalarAsync<long>(check, null,
                "select count(*) from platform.audit_event where tenant_id = @t and subject_kind = 'security_incident' and @id = any(subject_ids)",
                [("t", w.Tenant), ("id", id)]))
            .ShouldBeGreaterThanOrEqualTo(7);
    }

    [Fact]
    public async Task The_keepers_are_reminded_while_a_district_is_not_told_and_the_schema_holds_four_eyes()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync();
        await using ServiceProvider worker = Worker(w.Tenant);
        UserId alex = new(w.Alex);
        Guid id;
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, alex))
        {
            SecurityIncidents store = scope.ServiceProvider.GetRequiredService<SecurityIncidents>();
            id = (await store.OpenAsync(new IncidentInput("A laptop was stolen", "A staff laptop with a roster spreadsheet on it was stolen from a car.",
                ["names"], DateTimeOffset.UtcNow.AddDays(-8)), [w.Connection], alex, Ct)).Value;
            IncidentListItem item = (await store.ListAsync(openOnly: true, Ct)).Single();
            item.Late.ShouldBeTrue("eight days on, the district hasn't been told");
            item.DistrictsTold.ShouldBe(0);
        }

        await RemindAsync(worker, w.Tenant, id, IncidentDeadlineHandler.Late);
        await RemindAsync(worker, w.Tenant, id, IncidentDeadlineHandler.Late);
        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<long>(check, null,
                """
                select count(distinct payload->>'dedupeKey') from platform.outbox_message
                 where tenant_id = @t and message_type = 'platform.notification.requested' and payload->>'kind' = 'security_incident'
                """, [("t", w.Tenant)]))
            .ShouldBe(2, "Alex and Sam, once each");

        // Told some other way, there's nothing left to remind anyone of.
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant, alex))
        {
            SecurityIncidents store = scope.ServiceProvider.GetRequiredService<SecurityIncidents>();
            (await store.MarkToldByHandAsync(id, w.Connection, "ok", alex, Ct)).Error!.Code.ShouldBe("incident.told_note");
            (await store.MarkToldByHandAsync(id, w.Connection, "Phoned Pat Reyes, then sent a letter.", alex, Ct)).IsSuccess.ShouldBeTrue();
            (await store.RemoveDistrictAsync(id, w.Connection, alex, Ct)).Error!.Code.ShouldBe("incident.district_told");
        }

        await RemindAsync(worker, w.Tenant, id, IncidentDeadlineHandler.Due);
        (await Sql.ScalarAsync<long>(check, null,
                "select count(distinct payload->>'dedupeKey') from platform.outbox_message where tenant_id = @t and payload->>'kind' = 'security_incident'",
                [("t", w.Tenant)]))
            .ShouldBe(2, "nothing more once the district is told");

        // The schema refuses a notice approved by whoever wrote it, however it's written.
        PostgresException refused = await Should.ThrowAsync<PostgresException>(() => Sql.ExecAsync(check, null,
            """
            insert into integration.security_incident_notice (id, tenant_id, incident_id, audience, body, drafted_by, approved_by, approved_at)
            values (gen_random_uuid(), @t, @i, 'districts', 'Written straight in, approved by its writer.', @a, @a, now())
            """, [("t", w.Tenant), ("i", id), ("a", w.Alex)]));
        refused.ConstraintName.ShouldBe("ck_incident_notice_four_eyes");
    }

    private const string Words =
        "On 1 December we found that a roster export was readable by anyone with its link. It held names and schools. We removed it the same day. Questions: privacy@kettle.example.org.";

    private sealed record World(Guid Tenant, Guid Alex, Guid Sam, Guid Connection, Guid NoContact, Guid Parent, Guid Teen, Guid OtherParent);

    private async Task<World> SeedAsync()
    {
        World w = new(UuidV7.NewId(), UuidV7.NewId(), UuidV7.NewId(), UuidV7.NewId(), UuidV7.NewId(), UuidV7.NewId(), UuidV7.NewId(), UuidV7.NewId());
        Guid role = UuidV7.NewId();
        Guid household = UuidV7.NewId();
        Guid otherHousehold = UuidV7.NewId();
        Guid student = UuidV7.NewId();
        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        await Sql.SeedTenantAsync(connection, w.Tenant, "incidents-" + w.Tenant.ToString("N"));
        foreach (Guid adult in new[] { w.Alex, w.Sam, w.Parent, w.OtherParent })
        {
            await Sql.SeedUserAsync(connection, null, adult, w.Tenant, "adult");
        }

        await Sql.SeedUserAsync(connection, null, w.Teen, w.Tenant, "youth");
        await Sql.ExecAsync(connection, null,
            """
            update platform.tenant set student_privacy_pack = 'ny-ed-law-2d' where id = @t;
            insert into identity.app_role (id, tenant_id, name, normalized_name, concurrency_stamp) values (@r, @t, 'network_organiser', 'NETWORK_ORGANISER', 'c');
            insert into identity.app_role_claim (role_id, claim_type, claim_value) values (@r, 'brighttime:perm', 'incident.manage');
            insert into identity.app_user_role (user_id, role_id) values (@alex, @r), (@sam, @r);
            insert into integration.district_connection (id, tenant_id, provider, display_name, privacy_contact_name, privacy_contact_email, created_by, updated_by)
            values (@c, @t, 'oneroster', 'Kettle Central rosters', 'Pat Reyes', 'privacy@kcsd.example.org', @alex, @alex),
                   (@nc, @t, 'edfi', 'Lakeside rosters', null, null, @alex, @alex);
            insert into enrollment.family_profile (id, tenant_id, owner_user_id) values (@h, @t, @parent), (@oh, @t, @other);
            insert into enrollment.family_member (id, tenant_id, family_profile_id, user_id, member_role, first_name_enc, last_name_enc, date_of_birth_enc)
            values (@s, @t, @h, @teen, 'youth', '\x00', '\x00', '\x00'),
                   (gen_random_uuid(), @t, @oh, null, 'youth', '\x00', '\x00', '\x00');
            insert into integration.external_identity_map (id, tenant_id, connection_id, entity_kind, external_id_hash, internal_id)
            values (gen_random_uuid(), @t, @c, 'student', '\x01', @s);
            """,
            [("t", w.Tenant), ("r", role), ("alex", w.Alex), ("sam", w.Sam), ("c", w.Connection), ("nc", w.NoContact), ("h", household), ("oh", otherHousehold),
             ("parent", w.Parent), ("other", w.OtherParent), ("teen", w.Teen), ("s", student)]);
        return w;
    }

    private static async Task SendFamiliesAsync(ServiceProvider worker, Guid tenant, Guid notice)
    {
        await using AsyncServiceScope scope = Scope(worker, tenant, null);
        JobRecord job = new()
        {
            Id = UuidV7.NewId(),
            TenantId = tenant,
            JobType = IncidentFamiliesHandler.JobType,
            Payload = $$"""{"noticeId":"{{notice}}"}""",
        };
        await scope.ServiceProvider.GetRequiredService<IncidentFamiliesHandler>().ExecuteAsync(new JobExecutionContext(job, new TenantId(tenant), 1), Ct);
    }

    private static async Task RemindAsync(ServiceProvider worker, Guid tenant, Guid incident, string stage)
    {
        await using AsyncServiceScope scope = Scope(worker, tenant, null);
        JobRecord job = new()
        {
            Id = UuidV7.NewId(),
            TenantId = tenant,
            JobType = IncidentDeadlineHandler.JobType,
            Payload = $$"""{"incidentId":"{{incident}}","stage":"{{stage}}"}""",
        };
        await scope.ServiceProvider.GetRequiredService<IncidentDeadlineHandler>().ExecuteAsync(new JobExecutionContext(job, new TenantId(tenant), 1), Ct);
    }

    private static AsyncServiceScope Scope(ServiceProvider worker, Guid tenant, UserId? actor)
    {
        AsyncServiceScope scope = worker.CreateAsyncScope();
        TenantContext context = scope.ServiceProvider.GetRequiredService<TenantContext>();
        context.SetTenant(new TenantId(tenant), NewYork, Locale.English);
        if (actor is { } who)
        {
            context.SetActor(who, ActorKind.User);
        }

        return scope;
    }

    private ServiceProvider Worker(Guid tenant) =>
        TestHost.Worker(Cs, "incidents-" + tenant.ToString("N")[..8], services =>
        {
            string jobs = TestHost.As(Cs, TestHost.JobsLogin);
            services.AddScoped(sp => new AuditTrail(
                sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>(), sp.GetRequiredService<NpgsqlDataSource>()));
            services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
            services.AddBrightTimeDbContext<IdentityDbContext>(jobs, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
            services.AddBrightTimeDbContext<IntegrationsDbContext>(jobs, IntegrationsDbContext.SchemaName, IntegrationsDbContext.MigrationsHistoryTable);
            services.AddBrightTimeDbContext<EnrollmentDbContext>(jobs, EnrollmentDbContext.SchemaName, EnrollmentDbContext.MigrationsHistoryTable);
            services.AddFieldEncryption(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), development: true);
            services.AddScoped<IIdentityQueries, IdentityQueries>();
            services.AddScoped<IListingDetails, NoListings>();
            services.AddScoped<IEnrolmentQueries, EnrolmentQueries>();
            BrightTime.Modules.Integrations.IntegrationsServices.AddIncidentJobs(services);
        });

    // The families' notice never asks about listings; EnrolmentQueries takes them for other questions.
    private sealed class NoListings : IListingDetails
    {
        public Task<ListingDetail?> GetPublishedAsync(TenantId tenant, string slug, string locale, CancellationToken cancellationToken = default) =>
            Task.FromResult<ListingDetail?>(null);

        public Task<ListingDetail?> GetForReviewAsync(TenantId tenant, Guid listingId, string locale, CancellationToken cancellationToken = default) =>
            Task.FromResult<ListingDetail?>(null);
    }
}

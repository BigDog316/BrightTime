using System.Net;
using System.Text;
using System.Text.Json;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Enrollment.Family;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Integrations.EdFi;
using BrightTime.Modules.Integrations.OneRoster;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// The OneRoster sync (D160), against a district service faked in memory. A student is matched
/// only to a young person a family added, through a guardian whose confirmed email the district
/// lists, by name and (when given) day of birth; their grade and school are filled in when the
/// agreement allows. Only the agreement's fields are asked for, and anything else that comes is
/// named in the run and dropped. Nothing is ever created; the student id is kept only as a keyed
/// hash. A district that refuses fails the run with a code, and changes nothing. What a district
/// filled in can be taken back (D161): on a purge, when the agreement lapses, when a student isn't
/// matched for 30 days, or when the agreement drops the field; the family's own value comes back
/// where the district's is still there.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed partial class RosterSyncTests(DatabaseFixture database)
{
    private const string Secret = """{"client_id": "brighttime", "client_secret": "not-a-real-secret", "token_url": "https://auth.kcsd.example.org/token"}""";

    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static readonly string[] Everything =
        ["student_id", "first_name", "last_name", "guardian_email", "grade", "school", "date_of_birth", "enrollment_status"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Cs => database.ConnectionString;

    [Fact]
    public async Task Students_are_found_among_families_through_confirmed_guardians_and_nothing_is_created()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything);
        using FakeDistrict district = new(w);
        await using ServiceProvider worker = Worker(w.Tenant, district, withSecret: true);

        long membersBefore = await CountAsync("select count(*) from enrollment.family_member where tenant_id = @t", w.Tenant);

        RosterRunView run = (await RunAsync(worker, w))!;
        run.State.ShouldBe("succeeded", run.Error);
        run.Error.ShouldBeNull();
        run.Read.ShouldBe(5);
        run.Matched.ShouldBe(1, "José, through his mother's confirmed address and his day of birth");
        run.Unmatched.ShouldBe(2, "Ana's day of birth differs; Lee's guardian never confirmed her address");
        run.Ambiguous.ShouldBe(1, "two Kim Chens and no day of birth to tell them apart");
        run.Inactive.ShouldBe(1);
        run.Applied.ShouldBe(1);
        run.FieldsDropped.ShouldBe(["socialSecurityNumber"], "sent unasked, named and dropped");
        run.RequestedBy.ShouldBe(w.Organiser);

        // Only the agreement's fields were asked for, and demographics only because a day of birth is allowed.
        district.Scopes.ShouldHaveSingleItem().ShouldContain(OneRosterClient.DemographicsScope);
        district.Fields["students"].ShouldBe("sourcedId,givenName,familyName,agents,grades,primaryOrg,roles,status,enabledUser");
        district.Fields["users"].ShouldBe("sourcedId,email,roles");
        district.Fields["demographics"].ShouldBe("sourcedId,birthDate");
        district.Fields["schools"].ShouldBe("sourcedId,name,identifier");

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<string>(check, null,
                "select grade::text || ':' || school_id::text from enrollment.family_member where id = @m", [("m", w.Jose)]))
            .ShouldBe($"7:{w.MiddleSchool}", "grade 07 and the school matched by its NCES id");
        (await Sql.ScalarAsync<string>(check, null,
                "select coalesce(grade::text, '-') from enrollment.family_member where id = @m", [("m", w.Ana)]))
            .ShouldBe("4", "an unmatched student changes nothing");
        (await CountAsync("select count(*) from enrollment.family_member where tenant_id = @t", w.Tenant)).ShouldBe(membersBefore, "no one is added from a roster");

        // The district's id for the student is kept only as a keyed hash.
        byte[] hash;
        await using (NpgsqlCommand read = new("select external_id_hash from integration.external_identity_map where connection_id = @c and internal_id = @m", check))
        {
            read.Parameters.AddWithValue("c", w.Connection);
            read.Parameters.AddWithValue("m", w.Jose);
            hash = (byte[])(await read.ExecuteScalarAsync(Ct))!;
        }

        hash.Length.ShouldBe(32);
        Encoding.UTF8.GetString(hash).ShouldNotContain("s-jose");
        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(1);
        (await CountAsync(
                "select count(*) from platform.audit_event where tenant_id = @t and action = 'enrollment.family_member.roster_applied'", w.Tenant))
            .ShouldBe(1);
        (await CountAsync($"select count(*) from platform.audit_event where tenant_id = @t and action = '{RosterSync.Finished}'", w.Tenant)).ShouldBe(1);
        (await Sql.ScalarAsync<string>(check, null,
                "select last_sync_state from integration.district_connection where id = @c", [("c", w.Connection)]))
            .ShouldBe("succeeded");

        // Again: the remembered match holds even after the family corrects the name, and nothing needs changing.
        await Sql.ExecAsync(check, null, "update enrollment.family_member set last_name_enc = @n where id = @m",
            [("n", await EncryptAsync(worker, w.Tenant, "Ortiz-Vega")), ("m", w.Jose)]);
        RosterRunView again = (await RunAsync(worker, w))!;
        again.Matched.ShouldBe(1);
        again.Applied.ShouldBe(0);
        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(1);
    }

    [Fact]
    public async Task Only_the_fields_the_agreement_allows_are_asked_for_and_used()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(SyncReadiness.MatchingElements);
        using FakeDistrict district = new(w);
        await using ServiceProvider worker = Worker(w.Tenant, district, withSecret: true);

        RosterRunView run = (await RunAsync(worker, w))!;
        run.State.ShouldBe("succeeded", run.Error);

        // Without a day of birth, Ana is still the only Ana in her mother's household. Without enrolment
        // status, the student who left is read as another José, and two students can't both be him.
        run.Matched.ShouldBe(1);
        run.Ambiguous.ShouldBe(3, "two Josés and the Kims");
        run.Inactive.ShouldBe(0, "enrolment status isn't read, so no one counts as inactive");
        run.Applied.ShouldBe(0, "neither grade nor school is allowed");
        district.Scopes.ShouldHaveSingleItem().ShouldBe(OneRosterClient.CoreScope);
        district.Fields["students"].ShouldBe("sourcedId,givenName,familyName,agents");
        string.Join(",", district.Fields.Keys.Order(StringComparer.Ordinal)).ShouldBe("students,users", "no demographics, no schools");
        run.FieldsDropped.ShouldContain("grades", "the district sent them anyway");
    }

    [Fact]
    public async Task A_district_that_refuses_or_missing_credentials_fail_the_run_with_a_code_and_change_nothing()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything);

        using FakeDistrict quiet = new(w);
        using FakeDistrict refusing = new(w) { StudentsStatus = HttpStatusCode.Unauthorized };
        await using (ServiceProvider worker = Worker(w.Tenant, quiet, withSecret: false))
        {
            RosterRunView run = (await RunAsync(worker, w))!;
            run.State.ShouldBe("failed");
            run.Error.ShouldBe(OneRosterErrors.Credentials);
        }

        await using (ServiceProvider worker = Worker(w.Tenant, refusing, withSecret: true))
        {
            RosterRunView run = (await RunAsync(worker, w))!;
            run.State.ShouldBe("failed");
            run.Error.ShouldBe("oneroster.http_401");
            run.Read.ShouldBe(0);
        }

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<string>(check, null, "select coalesce(grade::text, '-') from enrollment.family_member where id = @m", [("m", w.Jose)]))
            .ShouldBe("6");
        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(0);
        (await Sql.ScalarAsync<string>(check, null, "select last_sync_state from integration.district_connection where id = @c", [("c", w.Connection)]))
            .ShouldBe("failed");
    }

    [Fact]
    public async Task Asking_for_a_sync_books_one_job_and_needs_a_ready_connection_that_is_on()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything);
        using FakeDistrict district = new(w);
        await using ServiceProvider worker = Worker(w.Tenant, district, withSecret: true);
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            (await store.RequestSyncAsync(w.Connection, new UserId(w.Organiser), Ct)).IsSuccess.ShouldBeTrue();
            (await store.RequestSyncAsync(w.Connection, new UserId(w.Organiser), Ct)).IsSuccess.ShouldBeTrue("a second ask is absorbed");
            (await store.FindAsync(w.Connection, Ct))!.SyncNeeds.ShouldBeEmpty();
        }

        (await CountAsync($"select count(*) from platform.job where tenant_id = @t and job_type = '{RosterSyncHandler.JobType}'", w.Tenant))
            .ShouldBe(1);

        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        await Sql.ExecAsync(connection, null, "update integration.district_connection set credential_ref = null where id = @c", [("c", w.Connection)]);
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            (await store.RequestSyncAsync(w.Connection, new UserId(w.Organiser), Ct)).Error!.Code.ShouldBe("district.sync_not_ready");
            (await store.FindAsync(w.Connection, Ct))!.SyncNeeds.ShouldBe([SyncReadiness.Credentials]);
            (await store.DisableAsync(w.Connection, new UserId(w.Organiser), Ct)).IsSuccess.ShouldBeTrue();
            (await store.RequestSyncAsync(w.Connection, new UserId(w.Organiser), Ct)).Error!.Code.ShouldBe("district.sync_off");

            // And a connection that's off doesn't run, even when its job does.
            (await scope.ServiceProvider.GetRequiredService<RosterSync>().RunAsync(w.Connection, null, Ct)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task A_purge_puts_back_the_familys_values_and_forgets_every_student()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything);
        using FakeDistrict district = new(w);
        await using ServiceProvider worker = Worker(w.Tenant, district, withSecret: true);

        (await RunAsync(worker, w))!.Applied.ShouldBe(1);
        (await JoseAsync()).ShouldBe($"7:{w.MiddleSchool}");

        // A new school year: the district moves José on. What the family had before the district stays what comes back.
        district.JoseGrade = "08";
        (await RunAsync(worker, w))!.Applied.ShouldBe(1);
        (await JoseAsync()).ShouldBe($"8:{w.MiddleSchool}");
        (await CountAsync("select count(*) from enrollment.roster_fact where tenant_id = @t", w.Tenant)).ShouldBe(2, "grade and school, one record each");

        // The family then picks his school themselves: that's theirs, and a purge leaves it.
        Guid chosen;
        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            chosen = await Sql.ScalarAsync<Guid>(connection, null, "select id from platform.school where tenant_id = @t and name = 'Kettle High School'", [("t", w.Tenant)]);
            await Sql.ExecAsync(connection, null, "update enrollment.family_member set school_id = @s where id = @m", [("s", chosen), ("m", w.Jose)]);
        }

        // Switched on, it can't be purged.
        await using (AsyncServiceScope scope = Scope(worker, w.Tenant))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            (await store.RequestPurgeAsync(w.Connection, new UserId(w.Organiser), Ct)).Error!.Code.ShouldBe("district.purge_on");
            (await store.FindAsync(w.Connection, Ct))!.Remembered.ShouldBe(1);
            (await store.DisableAsync(w.Connection, new UserId(w.Organiser), Ct)).IsSuccess.ShouldBeTrue();
            (await store.RequestPurgeAsync(w.Connection, new UserId(w.Organiser), Ct)).IsSuccess.ShouldBeTrue();
        }

        (await CountAsync($"select count(*) from platform.job where tenant_id = @t and job_type = '{DistrictPurgeHandler.JobType}'", w.Tenant)).ShouldBe(1);

        await using (AsyncServiceScope scope = Scope(worker, w.Tenant))
        {
            DistrictPurge purge = await scope.ServiceProvider.GetRequiredService<DistrictDataRetention>()
                .PurgeAsync(w.Connection, DistrictDataReasons.Organiser, w.Organiser, Ct);
            purge.ShouldBe(new DistrictPurge(1, 1));
            DistrictConnectionView after = (await scope.ServiceProvider.GetRequiredService<DistrictConnections>().FindAsync(w.Connection, Ct))!;
            after.Remembered.ShouldBe(0);
            after.DataPurgedAt.ShouldNotBeNull();
        }

        (await JoseAsync()).ShouldBe($"6:{chosen}", "grade back to the family's 6; the school they chose stays");
        (await CountAsync("select count(*) from enrollment.roster_fact where tenant_id = @t", w.Tenant)).ShouldBe(0);
        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(0);
        (await CountAsync(
                $"select count(*) from platform.audit_event where tenant_id = @t and action = '{DistrictDataRetention.Purged}' and detail->>'reason' = 'organiser'", w.Tenant))
            .ShouldBe(1);
        (await CountAsync("select count(*) from platform.audit_event where tenant_id = @t and action = 'enrollment.family_member.roster_restored'", w.Tenant))
            .ShouldBe(1);

        async Task<string> JoseAsync()
        {
            await using NpgsqlConnection c = await Sql.OpenAsync(Cs, Ct);
            return await Sql.ScalarAsync<string>(c, null,
                "select coalesce(grade::text, '-') || ':' || coalesce(school_id::text, '-') from enrollment.family_member where id = @m", [("m", w.Jose)]);
        }
    }

    [Fact]
    public async Task Each_night_forgets_students_not_matched_lately_fields_no_longer_allowed_and_old_runs()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything);
        using FakeDistrict district = new(w);
        await using ServiceProvider worker = Worker(w.Tenant, district, withSecret: true);
        (await RunAsync(worker, w))!.Applied.ShouldBe(1);

        // The agreement stops covering school: the school goes back; grade stays.
        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        await Sql.ExecAsync(connection, null,
            "update integration.district_connection set data_elements = array_remove(data_elements, 'school') where id = @c", [("c", w.Connection)]);
        await Sql.ExecAsync(connection, null,
            """
            insert into integration.roster_sync_run (id, tenant_id, connection_id, started_at, completed_at, state)
            values (gen_random_uuid(), @t, @c, now() - interval '400 days', now() - interval '400 days', 'succeeded')
            """, [("t", w.Tenant), ("c", w.Connection)]);
        DistrictAgeing first = await AgeAsync(worker, w);
        first.ShouldBe(new DistrictAgeing(1, 0, 1), "the school put back, nobody forgotten yet, the old run gone");
        (await Sql.ScalarAsync<string>(connection, null,
                "select coalesce(grade::text, '-') || ':' || coalesce(school_id::text, '-') from enrollment.family_member where id = @m", [("m", w.Jose)]))
            .ShouldBe("7:-");
        (await CountAsync("select count(*) from integration.roster_sync_run where tenant_id = @t", w.Tenant)).ShouldBe(1, "this year's run stays");

        // Not matched for 31 days: forgotten, and his grade goes back too.
        await Sql.ExecAsync(connection, null,
            "update integration.external_identity_map set last_seen_at = now() - interval '31 days' where connection_id = @c", [("c", w.Connection)]);
        (await AgeAsync(worker, w)).ShouldBe(new DistrictAgeing(1, 1, 0));
        (await Sql.ScalarAsync<string>(connection, null, "select coalesce(grade::text, '-') from enrollment.family_member where id = @m", [("m", w.Jose)]))
            .ShouldBe("6");
        (await CountAsync("select count(*) from enrollment.roster_fact where tenant_id = @t", w.Tenant)).ShouldBe(0);
        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(0);
        (await AgeAsync(worker, w)).ShouldBe(new DistrictAgeing(0, 0, 0), "nothing left to do");
    }

    [Fact]
    public async Task A_lapsed_agreement_removes_the_connections_data_that_night()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything);
        using FakeDistrict district = new(w);
        await using (ServiceProvider worker = Worker(w.Tenant, district, withSecret: true))
        {
            (await RunAsync(worker, w))!.Applied.ShouldBe(1);
        }

        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            await Sql.ExecAsync(connection, null, "update integration.district_connection set dpa_expires_on = current_date + 1 where id = @c", [("c", w.Connection)]);
        }

        // Two days on, the agreement has run out.
        await using (ServiceProvider later = Worker(w.Tenant, district, withSecret: true, new FixedClock(DateTimeOffset.UtcNow.AddDays(2))))
        {
            await using AsyncServiceScope scope = Scope(later, w.Tenant);
            (await scope.ServiceProvider.GetRequiredService<DistrictAgreementSweepHandler>().SweepAsync(bookNext: false, Ct)).Lapsed.ShouldBe(1);
        }

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<string>(check, null,
                "select coalesce(grade::text, '-') || ':' || coalesce(school_id::text, '-') from enrollment.family_member where id = @m", [("m", w.Jose)]))
            .ShouldBe("6:-");
        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(0);
        (await CountAsync(
                $"select count(*) from platform.audit_event where tenant_id = @t and action = '{DistrictDataRetention.Purged}' and detail->>'reason' = 'agreement_lapsed'", w.Tenant))
            .ShouldBe(1);
    }

    [Fact]
    public async Task A_sync_switched_off_part_way_stops_before_filling_anything_in()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything);
        using FakeDistrict district = new(w);
        district.BeforeUsers = async () =>
        {
            await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
            await Sql.ExecAsync(connection, null,
                "update integration.district_connection set is_enabled = false, switched_off_at = now(), switched_off_reason = 'organiser' where id = @c",
                [("c", w.Connection)]);
        };
        await using ServiceProvider worker = Worker(w.Tenant, district, withSecret: true);
        RosterRunView run = (await RunAsync(worker, w))!;
        run.State.ShouldBe("failed");
        run.Error.ShouldBe(RosterSync.SwitchedOff);
        run.Applied.ShouldBe(0);
        (await CountAsync("select count(*) from enrollment.roster_fact where tenant_id = @t", w.Tenant)).ShouldBe(0);
    }

    private static async Task<DistrictAgeing> AgeAsync(ServiceProvider worker, World w)
    {
        await using AsyncServiceScope scope = Scope(worker, w.Tenant);
        return await scope.ServiceProvider.GetRequiredService<DistrictDataRetention>().AgeAsync(Ct);
    }

    [Theory]
    [InlineData("PK", (short)-1)]
    [InlineData("KG", (short)0)]
    [InlineData("01", (short)1)]
    [InlineData(" 12 ", (short)12)]
    [InlineData("13", null)]
    [InlineData("PS", null)]
    [InlineData("7", null)]
    [InlineData(null, null)]
    public void Grades_are_read_as_ceds_codes(string? code, short? grade) => RosterSync.Grade(code).ShouldBe(grade);

    [Theory]
    [InlineData("José", "jose")]
    [InlineData("O'Brien-Smith", "obriensmith")]
    [InlineData("  Ana María ", "anamaria")]
    [InlineData("ÇELİK", "celik")]
    public void Names_are_compared_without_case_accents_or_punctuation(string name, string folded) => RosterMatching.Fold(name).ShouldBe(folded);

    [Theory]
    [InlineData("""{"client_id": "a", "client_secret": "b", "token_url": "https://auth.example.org/token"}""", true)]
    [InlineData("""{"client_id": "a", "client_secret": "b", "token_url": "http://auth.example.org/token"}""", false)]
    [InlineData("""{"client_id": "a", "token_url": "https://auth.example.org/token"}""", false)]
    [InlineData("not json", false)]
    public void Credentials_need_an_id_a_secret_and_an_https_token_address(string secret, bool good)
    {
        if (good)
        {
            OneRosterCredentials.Parse(secret).TokenUrl.Host.ShouldBe("auth.example.org");
        }
        else
        {
            Should.Throw<OneRosterException>(() => OneRosterCredentials.Parse(secret)).Message.ShouldBe(OneRosterErrors.Credentials);
        }
    }

    [Fact]
    public void The_nightly_sync_runs_at_half_past_four_county_time()
    {
        DateTimeOffset evening = new(2026, 12, 2, 23, 0, 0, TimeSpan.Zero);
        RosterSyncHandler.NextRun(evening, NewYork).ShouldBe(new DateTimeOffset(2026, 12, 3, 9, 30, 0, TimeSpan.Zero));
    }

    /// <summary>What a test seeds: a county with two schools, four households and an enabled connection.</summary>
    private sealed record World(
        Guid Tenant, Guid Connection, Guid Organiser, Guid MiddleSchool, Guid Jose, Guid Ana,
        string MotherEmail, string UnconfirmedEmail, string TwinsEmail);

    private async Task<World> SeedAsync(
        IReadOnlyList<string> elements, string provider = DistrictProviders.OneRoster, string? apiProfile = null,
        string address = "https://roster.kcsd.example.org/ims/oneroster/rostering/v1p2", string? hostKey = null)
    {
        Guid tenant = UuidV7.NewId();
        Guid district = UuidV7.NewId();
        Guid middle = UuidV7.NewId();
        Guid high = UuidV7.NewId();
        Guid connectionId = UuidV7.NewId();
        Guid organiser = UuidV7.NewId();
        Guid other = UuidV7.NewId();
        Guid mother = UuidV7.NewId(), unconfirmed = UuidV7.NewId(), twinsParent = UuidV7.NewId();
        Guid jose = UuidV7.NewId(), ana = UuidV7.NewId();
        string n = tenant.ToString("N")[..12];
        World w = new(tenant, connectionId, organiser, middle, jose, ana, $"maria.{n}@example.org", $"lee.{n}@example.org", $"chen.{n}@example.org");

        await using ServiceProvider keys = Keys(false);
        IFieldCipher cipher = keys.GetRequiredService<IFieldCipher>();
        async Task<byte[]> E(string value) => (await cipher.EncryptAsync(new TenantId(tenant), value, Ct))!;

        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        await Sql.SeedTenantAsync(connection, tenant, "roster-" + tenant.ToString("N"));
        foreach ((Guid id, string email, bool confirmed) in new[] { (mother, w.MotherEmail, true), (unconfirmed, w.UnconfirmedEmail, false), (twinsParent, w.TwinsEmail, true) })
        {
            await Sql.SeedUserAsync(connection, null, id, tenant, "adult");
            await Sql.ExecAsync(connection, null, "update identity.app_user set email = @e, normalized_email = upper(@e), email_confirmed = @c where id = @id",
                [("e", email), ("c", confirmed), ("id", id)]);
        }

        await Sql.ExecAsync(connection, null,
            """
            insert into platform.school_district (id, tenant_id, name) values (@d, @t, 'Kettle Central School District');
            insert into platform.school (id, tenant_id, district_id, name, nces_school_id) values
              (@ms, @t, @d, 'Kettle Middle School', '360000000001'), (@hs, @t, @d, 'Kettle High School', null);
            insert into integration.district_connection (id, tenant_id, district_id, provider, display_name, base_url, purpose, data_elements,
                                                         dpa_reference, dpa_signed_on, dpa_expires_on, credential_ref, is_enabled, enabled_at, enabled_by,
                                                         created_by, updated_by, privacy_contact_name, privacy_contact_email, api_profile, host_key)
            values (@c, @t, @d, @provider, 'Kettle Central rosters', @address,
                    'Matching enrolled students to the county''s free after-school places by school and grade.', @el,
                    'KCSD-DPA-2026-04', current_date - 30, current_date + 300, 'kcsd.oneroster', true, now(), @o, @other, @other,
                    'Pat Reyes', 'privacy@kcsd.example.org', @profile, @hostKey);
            insert into platform.feature_flag (tenant_id, key, is_enabled) values (@t, 'integrations.district_connections', true);
            """,
            [("t", tenant), ("d", district), ("ms", middle), ("hs", high), ("c", connectionId), ("el", elements.ToArray()), ("o", organiser), ("other", other),
             ("provider", provider), ("address", address), ("profile", (object?)apiProfile ?? DBNull.Value), ("hostKey", (object?)hostKey ?? DBNull.Value)]);

        // María's household: José (grade 6, no school yet) and Ana; Lee's, whose mother never confirmed her address;
        // the Chens', with two young people called Kim.
        Guid p1 = UuidV7.NewId(), p2 = UuidV7.NewId(), p3 = UuidV7.NewId();
        await Sql.ExecAsync(connection, null,
            "insert into enrollment.family_profile (id, tenant_id, owner_user_id) values (@p1, @t, @u1), (@p2, @t, @u2), (@p3, @t, @u3)",
            [("p1", p1), ("p2", p2), ("p3", p3), ("t", tenant), ("u1", mother), ("u2", unconfirmed), ("u3", twinsParent)]);
        foreach ((Guid id, Guid profile, string first, string last, string dob, short? grade) in new[]
                 {
                     (jose, p1, "José", "Ortiz", "2013-04-05", (short?)6),
                     (ana, p1, "Ana", "Ortiz", "2016-01-01", (short?)4),
                     (UuidV7.NewId(), p2, "Lee", "Park", "2014-02-02", (short?)null),
                     (UuidV7.NewId(), p3, "Kim", "Chen", "2012-03-03", (short?)null),
                     (UuidV7.NewId(), p3, "Kim", "Chen", "2015-06-06", (short?)null),
                 })
        {
            await Sql.ExecAsync(connection, null,
                """
                insert into enrollment.family_member (id, tenant_id, family_profile_id, member_role, first_name_enc, last_name_enc, date_of_birth_enc, grade)
                values (@id, @t, @p, 'youth', @f, @l, @dob, @g)
                """,
                [("id", id), ("t", tenant), ("p", profile), ("f", await E(first)), ("l", await E(last)), ("dob", await E(dob)),
                 ("g", grade is { } g ? g : DBNull.Value)]);
        }

        return w;
    }

    private static async Task<RosterRunView?> RunAsync(ServiceProvider worker, World w)
    {
        await using AsyncServiceScope scope = Scope(worker, w.Tenant);
        return await scope.ServiceProvider.GetRequiredService<RosterSync>().RunAsync(w.Connection, w.Organiser, Ct);
    }

    private async Task<long> CountAsync(string sql, Guid tenant)
    {
        await using NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct);
        return await Sql.ScalarAsync<long>(connection, null, sql, [("t", tenant)]);
    }

    private static async Task<byte[]> EncryptAsync(ServiceProvider worker, Guid tenant, string value) =>
        (await worker.GetRequiredService<IFieldCipher>().EncryptAsync(new TenantId(tenant), value, Ct))!;

    private static AsyncServiceScope Scope(ServiceProvider worker, Guid tenant)
    {
        AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), NewYork, Locale.English);
        return scope;
    }

    private static IConfiguration Configuration(bool withSecret, string? secret = null)
    {
        Dictionary<string, string?> settings = new(StringComparer.Ordinal)
        {
            ["Security:DataKeys:0:Version"] = "1",
            ["Security:DataKeys:0:KeyRef"] = "roster-1",
            ["Security:Keys:roster-1"] = Convert.ToBase64String(Enumerable.Repeat((byte)61, 32).ToArray()),
        };
        if (withSecret)
        {
            settings["Security:Secrets:kcsd.oneroster"] = secret ?? Secret;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static ServiceProvider Keys(bool withSecret) =>
        new ServiceCollection().AddFieldEncryption(Configuration(withSecret), development: false).BuildServiceProvider();

    private ServiceProvider Worker(
        Guid tenant, HttpMessageHandler district, bool withSecret, IClock? clock = null, IRosterFileDrop? files = null, string? secret = null) =>
        TestHost.Worker(Cs, "roster-" + tenant.ToString("N")[..8], services =>
        {
            string jobs = TestHost.As(Cs, TestHost.JobsLogin);
            if (clock is not null)
            {
                services.AddSingleton(clock);
            }

            services.AddFieldEncryption(Configuration(withSecret, secret), development: false);
            services.AddScoped(sp => new AuditTrail(
                sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>(), sp.GetRequiredService<NpgsqlDataSource>()));
            services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
            services.AddBrightTimeDbContext<IdentityDbContext>(jobs, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
            services.AddBrightTimeDbContext<EnrollmentDbContext>(jobs, EnrollmentDbContext.SchemaName, EnrollmentDbContext.MigrationsHistoryTable);
            services.AddBrightTimeDbContext<IntegrationsDbContext>(jobs, IntegrationsDbContext.SchemaName, IntegrationsDbContext.MigrationsHistoryTable);
            services.AddScoped<IIdentityQueries, IdentityQueries>();
            services.AddScoped<IRosterMatching, RosterMatching>();
            services.AddScoped<DistrictConnections>();
            services.AddScoped(_ => new OneRosterClient(new HttpClient(district, disposeHandler: false)));
            services.AddScoped(_ => new EdFiClient(new HttpClient(district, disposeHandler: false)));
            services.AddScoped<EdFiRoster>();
            services.AddSingleton<IRosterFileDrop>(files ?? new FakeDrop([]));
            services.AddScoped<OneRosterFiles>();
            services.AddScoped<RosterSync>();
            services.AddScoped<DistrictDataRetention>();
            services.AddScoped<DistrictAgreementSweepHandler>();
        });

    /// <summary>
    /// A district's OneRoster 1.2 service, in memory: a token endpoint and four collections, one
    /// page each. It records the scopes and fields it's asked for, and sends what it likes back,
    /// including a field nobody asked for.
    /// </summary>
    private sealed class FakeDistrict(World w) : HttpMessageHandler
    {
        public HttpStatusCode StudentsStatus { get; init; } = HttpStatusCode.OK;

        /// <summary>José's grade as the district has it.</summary>
        public string JoseGrade { get; set; } = "07";

        /// <summary>Something to do as the sync asks for the guardians, part-way through its run.</summary>
        public Func<Task>? BeforeUsers { get; set; }

        public List<string> Scopes { get; } = [];

        public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == "auth.kcsd.example.org")
            {
                string form = await request.Content!.ReadAsStringAsync(cancellationToken);
                Scopes.Add(Uri.UnescapeDataString(form.Split('&').Single(p => p.StartsWith("scope=", StringComparison.Ordinal))[6..].Replace('+', ' ')));
                request.Headers.Authorization!.Scheme.ShouldBe("Basic");
                return Json(new { access_token = "t0ken", token_type = "bearer", expires_in = 3600 });
            }

            request.Headers.Authorization!.Parameter.ShouldBe("t0ken");
            string collection = uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..];
            Fields[collection] = Uri.UnescapeDataString(System.Web.HttpUtility.ParseQueryString(uri.Query)["fields"] ?? "");
            if (collection == "users" && BeforeUsers is { } before)
            {
                await before();
            }

            return collection switch
            {
                "students" when StudentsStatus != HttpStatusCode.OK => new HttpResponseMessage(StudentsStatus) { Content = new StringContent("go away: secret detail") },
                "students" => Json(new
                {
                    students = new object[]
                    {
                        Student("s-jose", "Jose", "Ortiz", JoseGrade, "org-ms", "u-maria", "active", socialSecurityNumber: "000-00-0000"),
                        Student("s-ana", "Ana", "Ortiz", "04", "org-ms", "u-maria", "active"),
                        Student("s-lee", "Lee", "Park", "06", "org-ms", "u-lee", "active"),
                        Student("s-kim", "Kim", "Chen", "08", "org-ms", "u-chen", "active"),
                        Student("s-gone", "Jose", "Ortiz", "07", "org-ms", "u-maria", "tobedeleted"),
                    },
                }),
                "users" => Json(new
                {
                    users = new object[]
                    {
                        new { sourcedId = "u-maria", email = w.MotherEmail.ToUpperInvariant(), roles = new[] { new { role = "parent" } } },
                        new { sourcedId = "u-lee", email = w.UnconfirmedEmail, roles = new[] { new { role = "guardian" } } },
                        new { sourcedId = "u-chen", email = w.TwinsEmail, roles = new[] { new { role = "parent" } } },
                        new { sourcedId = "u-teacher", email = w.MotherEmail, roles = new[] { new { role = "teacher" } } },
                    },
                }),
                "demographics" => Json(new
                {
                    demographics = new object[]
                    {
                        new { sourcedId = "s-jose", birthDate = "2013-04-05" },
                        new { sourcedId = "s-ana", birthDate = "2016-01-02" },
                        new { sourcedId = "s-lee", birthDate = "2014-02-02" },
                    },
                }),
                "schools" => Json(new
                {
                    schools = new object[] { new { sourcedId = "org-ms", name = "KETTLE MIDDLE", identifier = "360000000001" } },
                }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        }

        private static Dictionary<string, object> Student(
            string id, string first, string last, string grade, string org, string agent, string status, string? socialSecurityNumber = null)
        {
            Dictionary<string, object> s = new(StringComparer.Ordinal)
            {
                ["sourcedId"] = id,
                ["status"] = status,
                ["enabledUser"] = true,
                ["givenName"] = first,
                ["familyName"] = last,
                ["grades"] = new[] { grade },
                ["primaryOrg"] = new { sourcedId = org, type = "org" },
                ["agents"] = new[] { new { sourcedId = agent, type = "user" } },
            };
            if (socialSecurityNumber is not null)
            {
                s["socialSecurityNumber"] = socialSecurityNumber;
            }

            return s;
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}

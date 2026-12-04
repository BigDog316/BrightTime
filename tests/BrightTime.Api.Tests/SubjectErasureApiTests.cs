using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrightTime.Abstractions.Security;
using BrightTime.Abstractions.Storage;
using BrightTime.Hosting.Auth;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Media;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Analytics.Persistence;
using BrightTime.Modules.Attendance.Persistence;
using BrightTime.Modules.Community.Persistence;
using BrightTime.Modules.Directory.Persistence;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Identity.Rights;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.Modules.Learning.Persistence;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Platform.Media;
using BrightTime.Modules.Platform.Persistence;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Api.Tests;

/// <summary>
/// Deleting an account (D164): asked for in the app, which signs its person out everywhere, and
/// withdrawn by signing in again; carried out by the worker on its day, every module erasing its
/// part and the account left a tombstone, the audit log no longer naming them. A guardian deletes
/// a child profile; while they're its only guardian, their own deletion waits. And every column
/// that names a person has been decided for erasing as it has for the copy.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class SubjectErasureApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";

    /// <summary>The worker's erasure ledger (D173), one for the run.</summary>
    private static readonly string LedgerFolder = System.IO.Directory.CreateTempSubdirectory("brighttime-ledger-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private async Task<(HttpClient Client, TokenPair Tokens, Guid User)> SignedInAsync(string email, string? password = null)
    {
        password ??= await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        Guid user = await api.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", email));
        return (ApiFixture.WithBearer(api.Client(), tokens.AccessToken), tokens, user);
    }

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        (await JsonAsync(response, status)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);

    private Task<long> CountAsync(string sql, params (string Name, object Value)[] parameters) => api.ScalarAsync<long>(sql, parameters);

    private Task<long> AuditNamingAsync(Guid person) =>
        CountAsync("select count(*) from platform.audit_event where actor_id = @p or @p = any(subject_ids) or strpos(detail::text, @t) > 0",
            ("p", person), ("t", person.ToString()));

    [Fact]
    public async Task A_guardian_deletes_a_child_profile_then_their_own_account_and_the_worker_erases_both()
    {
        RequireDatabase();
        string email = await api.NewAdultAsync("erase");
        string password = await api.SetPasswordAsync(email);
        (HttpClient guardian, TokenPair first, Guid guardianId) = await SignedInAsync(email, password);
        (HttpClient organiser, _, _) = await SignedInAsync(Organiser);
        using (organiser)
        {
            // A child profile, verified, in the guardian's household.
            string month = DateTime.UtcNow.AddYears(-8).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            JsonElement made = await JsonAsync(await guardian.PostAsJsonAsync("api/v1/children", new { givenName = "Linnea", birthMonth = month, relationship = "parent" }, Ct), HttpStatusCode.Created);
            Guid child = made.GetProperty("id").GetGuid();
            (await organiser.PostAsync(Relative($"api/v1/organiser/guardian-links/{made.GetProperty("link").GetProperty("id").GetGuid()}/attest"), null, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            await JsonAsync(await guardian.PutAsJsonAsync("api/v1/family-profile", new { householdSize = 2 }, Ct));
            string dob = DateTime.UtcNow.AddYears(-8).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Guid member = (await JsonAsync(await guardian.PostAsJsonAsync("api/v1/family-profile/members",
                new { role = "child", firstName = "Linnea", lastName = "Oyelaran", dateOfBirth = dob }, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
            await JsonAsync(await guardian.PutAsJsonAsync($"api/v1/family-profile/members/{member}/account", new { userId = child }, Ct));

            // Their own deletion first: asked, held while they're the child's only guardian, and
            // they're signed out everywhere.
            JsonElement own = await JsonAsync(await guardian.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "delete" }, Ct), HttpStatusCode.Created);
            own.GetProperty("kind").GetString().ShouldBe("delete");
            own.GetProperty("state").GetString().ShouldBe("received");
            own.GetProperty("forChild").GetBoolean().ShouldBeFalse();
            own.GetProperty("heldFor").EnumerateArray().Select(h => h.GetString()).ShouldBe([ErasureHolds.ChildProfiles]);
            own.GetProperty("dueAt").GetDateTimeOffset().ShouldBeInRange(DateTimeOffset.UtcNow.AddDays(14).AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(14).AddMinutes(5));
            Guid ownId = own.GetProperty("id").GetGuid();
            (await CountAsync("select count(*) from platform.outbox_message where payload->>'dedupeKey' = @k", ("k", $"subject_request.delete_asked:{ownId:N}"))).ShouldBe(1);
            (await CountAsync("select count(*) from platform.job where job_type = 'identity.subject_erase' and unique_key = @k and state = 'ready'",
                ("k", $"identity.subject_erase:{ownId:N}"))).ShouldBe(1);
            using (HttpClient anonymous = api.Client())
            {
                (await anonymous.PostAsJsonAsync("api/v1/auth/token/refresh", new { refreshToken = first.RefreshToken }, Ct)).IsSuccessStatusCode.ShouldBeFalse("signed out everywhere");
            }

            guardian.Dispose();
            (guardian, _, _) = await SignedInAsync(email, password);
            await ProblemAsync(await guardian.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "delete" }, Ct), HttpStatusCode.Conflict, "subject_request.already_asked");

            // On its day the worker finds it still held, and looks again in a day.
            await api.ExecuteAsync("update identity.subject_request set verified_at = now() - interval '15 days', due_at = now() - interval '1 second' where id = @i", ("i", ownId));
            await EraseAsync(ownId);
            (await api.ScalarAsync<string>("select state from identity.subject_request where id = @i", ("i", ownId))).ShouldBe("received");
            (await api.ScalarAsync<bool>(
                "select run_after > now() + interval '23 hours' from platform.job where unique_key = @k and state = 'ready'", ("k", $"identity.subject_erase:{ownId:N}"))).ShouldBeTrue();
            (await api.ScalarAsync<string>("select status from identity.app_user where id = @u", ("u", guardianId))).ShouldBe("active");

            // Signing in again and keeping the account withdraws it.
            (await guardian.PostAsync(Relative($"api/v1/me/subject-requests/{ownId}/withdraw"), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

            // The child profile: asked by its guardian, who stays signed in.
            JsonElement asked = await JsonAsync(await guardian.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "delete", childId = child }, Ct), HttpStatusCode.Created);
            asked.GetProperty("forChild").GetBoolean().ShouldBeTrue();
            asked.GetProperty("subjectName").GetString().ShouldBe("Linnea");
            asked.GetProperty("heldFor").ValueKind.ShouldBe(JsonValueKind.Null);
            Guid childId = asked.GetProperty("id").GetGuid();
            (await CountAsync("select count(*) from platform.outbox_message where payload->>'dedupeKey' = @k", ("k", $"subject_request.delete_asked:{childId:N}"))).ShouldBe(1);
            (await guardian.GetAsync(Relative("api/v1/me/subject-requests"), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await AuditNamingAsync(child)).ShouldBeGreaterThan(0);

            // Not before its day.
            await EraseAsync(childId);
            (await api.ScalarAsync<string>("select status from identity.app_user where id = @u", ("u", child))).ShouldBe("active");

            await api.ExecuteAsync("update identity.subject_request set verified_at = now() - interval '15 days', due_at = now() - interval '1 second' where id = @i", ("i", childId));
            await EraseAsync(childId);
            await TombstoneAsync(child);
            (await CountAsync("select count(*) from identity.guardian_link where child_user_id = @c", ("c", child))).ShouldBe(0);
            (await CountAsync("select count(*) from enrollment.family_member where user_id = @c", ("c", child))).ShouldBe(0);
            (await AuditNamingAsync(child)).ShouldBe(0, "the audit log no longer names them");
            (await api.ScalarAsync<string>("select state from identity.subject_request where id = @i", ("i", childId))).ShouldBe("completed");
            (await CountAsync("select count(*) from platform.outbox_message where payload->>'dedupeKey' = @k", ("k", $"subject_request.child_deleted:{childId:N}"))).ShouldBe(1);
            JsonElement listed = (await guardian.GetFromJsonAsync<JsonElement>("api/v1/me/subject-requests", Ct)).EnumerateArray()
                .Single(r => r.GetProperty("id").GetGuid() == childId);
            listed.GetProperty("state").GetString().ShouldBe("completed");

            // Run twice, it changes nothing.
            await EraseAsync(childId);

            // Now nothing holds theirs; asked again, it's carried out on its day.
            Guid again = (await JsonAsync(await guardian.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "delete" }, Ct), HttpStatusCode.Created))
                .GetProperty("id").GetGuid();
            guardian.Dispose();
            await api.ExecuteAsync("update identity.subject_request set verified_at = now() - interval '15 days', due_at = now() - interval '1 second' where id = @i", ("i", again));
            await EraseAsync(again);
            await TombstoneAsync(guardianId);
            (await CountAsync("select count(*) from enrollment.family_profile where owner_user_id = @u", ("u", guardianId))).ShouldBe(0,
                "a household nothing relies on goes with its owner");
            (await CountAsync("select count(*) from enrollment.family_member where id = @m", ("m", member))).ShouldBe(0);
            (await CountAsync("select count(*) from identity.refresh_token where user_id = @u", ("u", guardianId))).ShouldBe(0);
            (await CountAsync("select count(*) from notify.notification where user_id = @u", ("u", guardianId))).ShouldBe(0);
            (await AuditNamingAsync(guardianId)).ShouldBe(0);
            (await api.ScalarAsync<string>("select state from identity.subject_request where id = @i", ("i", again))).ShouldBe("completed");
            (await CountAsync("select count(*) from identity.subject_request where subject_user_id = @u", ("u", guardianId))).ShouldBe(2,
                "only the records of deletions stay, the one they withdrew too");
            (await CountAsync("select count(*) from identity.subject_request where requested_by_user_id = @u and kind = 'delete'", ("u", guardianId))).ShouldBe(3,
                "their own two and the child profile's");
            await Should.ThrowAsync<HttpRequestException>(() => api.SignInAsync(email, password));
        }
    }

    [Fact]
    public async Task A_young_persons_deletion_tells_their_guardians_and_waits_for_a_safety_matter()
    {
        RequireDatabase();
        string youthEmail = await api.NewAdultAsync("erase-youth");
        (HttpClient youth, _, Guid youthId) = await SignedInAsync(youthEmail);
        (HttpClient guardian, _, Guid guardianId) = await SignedInAsync(await api.NewAdultAsync("erase-guardian"));
        Guid other = await api.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", Organiser));
        using (youth)
        using (guardian)
        {
            // As a young person with a verified guardian, kept apart from someone else.
            await api.ExecuteAsync("update identity.app_user set account_kind = 'youth' where id = @u", ("u", youthId));
            await api.ExecuteAsync(
                """
                insert into identity.guardian_link (id, tenant_id, guardian_user_id, child_user_id, relationship, status, verification_method, verified_at)
                values (gen_random_uuid(), @t, @g, @y, 'parent', 'verified', 'org_attested', now())
                """, ("t", api.Data.TenantId), ("g", guardianId), ("y", youthId));
            await api.ExecuteAsync(
                """
                insert into identity.restricted_contact (id, tenant_id, protected_user_id, restricted_user_id, reason_kind, created_by)
                values (gen_random_uuid(), @t, @o, @y, 'user_block', @o)
                """, ("t", api.Data.TenantId), ("o", other), ("y", youthId));

            JsonElement asked = await JsonAsync(await youth.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "delete" }, Ct), HttpStatusCode.Created);
            Guid id = asked.GetProperty("id").GetGuid();
            asked.GetProperty("heldFor").EnumerateArray().Select(h => h.GetString()).ShouldBe([ErasureHolds.Safety], "said only as a safety matter");
            (await CountAsync("select count(*) from platform.outbox_message where payload->>'dedupeKey' = @k", ("k", $"subject_request.youth_delete_asked:{id:N}:{guardianId:N}")))
                .ShouldBe(1, "their guardian is told");

            // The county sees it, held, with nothing to answer.
            (HttpClient organiser, _, _) = await SignedInAsync(Organiser);
            using (organiser)
            {
                JsonElement item = (await organiser.GetFromJsonAsync<JsonElement>("api/v1/organiser/subject-requests", Ct)).EnumerateArray()
                    .Single(r => r.GetProperty("id").GetGuid() == id);
                item.GetProperty("kind").GetString().ShouldBe("delete");
                item.GetProperty("heldFor").EnumerateArray().Select(h => h.GetString()).ShouldBe([ErasureHolds.Safety]);
                await ProblemAsync(await organiser.PostAsync(Relative($"api/v1/organiser/subject-requests/{id}/take"), null, Ct),
                    HttpStatusCode.NotFound, "subject_request.not_found");
            }

            await api.ExecuteAsync("update identity.subject_request set verified_at = now() - interval '15 days', due_at = now() - interval '1 second' where id = @i", ("i", id));
            await EraseAsync(id);
            (await api.ScalarAsync<string>("select state from identity.subject_request where id = @i", ("i", id))).ShouldBe("received");
            (await api.ScalarAsync<string>("select status from identity.app_user where id = @u", ("u", youthId))).ShouldBe("active");

            // Once it's lifted, it's carried out.
            await api.ExecuteAsync("update identity.restricted_contact set expires_at = now() - interval '1 second' where restricted_user_id = @y", ("y", youthId));
            await EraseAsync(id);
            await TombstoneAsync(youthId);
            (await CountAsync("select count(*) from identity.guardian_link where child_user_id = @y", ("y", youthId))).ShouldBe(0);
            (await AuditNamingAsync(youthId)).ShouldBe(0);
        }
    }

    [Fact]
    public async Task The_last_owner_of_an_organisation_waits()
    {
        RequireDatabase();
        Guid owner = await api.ScalarAsync<Guid>(
            """
            select m.user_id from directory.org_membership m join directory.organisation o on o.id = m.org_id
             where m.tenant_id = @t and m.status = 'active' and m.org_role in ('owner','admin') and o.status not in ('withdrawn','rejected')
               and not exists (select 1 from directory.org_membership x where x.org_id = m.org_id and x.user_id <> m.user_id
                                and x.status = 'active' and x.org_role in ('owner','admin'))
             limit 1
            """, ("t", api.Data.TenantId));
        IReadOnlyList<string> holds = await WorkerAsync(async sp =>
        {
            List<string> all = [];
            foreach (ISubjectErasure erasure in sp.GetServices<ISubjectErasure>())
            {
                all.AddRange(await erasure.HoldsAsync(new UserId(owner), Ct));
            }

            return (IReadOnlyList<string>)all;
        });
        holds.ShouldContain(ErasureHolds.Organisation);
    }

    [Fact]
    public async Task Every_column_that_names_a_person_is_decided_for_erasing()
    {
        RequireDatabase();
        string columns = await api.ScalarAsync<string>(
            """
            select string_agg(name, ',' order by name) from (
            select c.conrelid::regclass::text || '.' || a.attname as name
              from pg_constraint c join pg_attribute a on a.attrelid = c.conrelid and a.attnum = any(c.conkey)
             where c.contype = 'f' and c.confrelid = 'identity.app_user'::regclass
            union
            select table_schema || '.' || table_name || '.' || column_name
              from information_schema.columns
             where column_name like '%user\_id' and table_schema in
                   ('platform','identity','directory','opportunity','enrollment','attendance','learning','community',
                    'workforce','landscape','analytics','notify','integration')) named
            """);
        HashSet<string> inDatabase = [.. columns.Split(',')];

        await using AsyncServiceScope scope = api.Factory.Services.CreateAsyncScope();
        List<ISubjectErasure> modules = [.. scope.ServiceProvider.GetServices<ISubjectErasure>()];
        modules.Select(m => m.Name).ShouldBeUnique();
        modules.ShouldContain(m => m.Name == IdentitySubjectErasure.ModuleName);
        HashSet<string> decided = [.. modules.SelectMany(m => m.Columns.Keys)];
        modules.SelectMany(m => m.Columns.Keys).Count().ShouldBe(decided.Count, "each column is one module's to decide");
        inDatabase.Except(decided).Order().ShouldBeEmpty("say what erasing an account does with these");
        decided.Except(inDatabase).Order().ShouldBeEmpty("these aren't in the database any more");
        modules.SelectMany(m => m.Columns.Values).ShouldAllBe(said => said.Length > 20);

        // The copy and the erasure are written module by module alike.
        scope.ServiceProvider.GetServices<ISubjectData>().Count().ShouldBe(modules.Count);
    }

    [Fact]
    public async Task A_completed_deletion_is_written_to_the_ledger_and_after_a_restore_is_erased_again()
    {
        RequireDatabase();

        // A deletion carried out is written down once, outside the database.
        (HttpClient first, _, Guid firstId) = await SignedInAsync(await api.NewAdultAsync("ledger"));
        Guid done;
        using (first)
        {
            done = (await JsonAsync(await first.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "delete" }, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        }

        await DueNowAsync(done);
        await EraseAsync(done);
        await EraseAsync(done);
        ErasureRecord written = FolderErasureLedger.Read(LedgerFolder).Single(r => r.RequestId == done);
        written.ShouldBe(new ErasureRecord(api.Data.TenantId, done, firstId, firstId, written.CompletedAt));
        written.CompletedAt.ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
        System.IO.Directory.GetFiles(LedgerFolder, $"*-{done:N}.json").Length.ShouldBe(1);

        // As a restore leaves things: one person whose deletion the database has no record of,
        // one whose deletion is back to waiting for its day, one still erased, one never here.
        (HttpClient missing, _, Guid missingId) = await SignedInAsync(await api.NewAdultAsync("ledger-missing"));
        (HttpClient waiting, _, Guid waitingId) = await SignedInAsync(await api.NewAdultAsync("ledger-waiting"));
        Guid waitingRequest;
        using (missing)
        using (waiting)
        {
            waitingRequest = (await JsonAsync(await waiting.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "delete" }, Ct), HttpStatusCode.Created))
                .GetProperty("id").GetGuid();
        }

        Guid missingRequest = Guid.CreateVersion7();
        DateTimeOffset at = DateTimeOffset.UtcNow.AddDays(-1);
        ErasureRecord[] ledger =
        [
            written,
            new(api.Data.TenantId, missingRequest, missingId, Guid.NewGuid(), at),
            new(api.Data.TenantId, waitingRequest, waitingId, waitingId, at),
            new(api.Data.TenantId, Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid(), at),
        ];

        ErasureReplayResult replayed = await WorkerAsync(sp => ErasureReplay.ReplayAsync(sp.GetRequiredService<IServiceScopeFactory>(), ledger, Ct));
        replayed.Records.Select(r => r.Outcome).ShouldBe([ReplayedDeletion.AlreadyErased, ReplayedDeletion.Booked, ReplayedDeletion.Booked, ReplayedDeletion.NoAccount]);
        foreach ((Guid request, Guid person) in new[] { (missingRequest, missingId), (waitingRequest, waitingId) })
        {
            (await api.ScalarAsync<string>("select state from identity.subject_request where id = @i", ("i", request))).ShouldBe("in_progress");
            (await api.ScalarAsync<Guid>("select requested_by_user_id from identity.subject_request where id = @i", ("i", request))).ShouldBe(person,
                "a requester the database doesn't know is the person themselves");
            (await api.ScalarAsync<bool>(
                "select bool_and(run_after <= now()) and count(*) = 1 from platform.job where unique_key = @k and state = 'ready'",
                ("k", $"identity.subject_erase:{request:N}"))).ShouldBeTrue("one job, due now");
            (await CountAsync("select count(*) from platform.audit_event where action = @a and @p = any(subject_ids)", ("a", SubjectRequests.Replayed), ("p", person)))
                .ShouldBe(1);
        }

        // The worker then erases them as it did the first time, and a second replay finds nothing to do.
        await EraseAsync(missingRequest);
        await EraseAsync(waitingRequest);
        await TombstoneAsync(missingId);
        await TombstoneAsync(waitingId);
        (await AuditNamingAsync(missingId)).ShouldBe(0);
        (await AuditNamingAsync(waitingId)).ShouldBe(0);
        List<Guid> now = [.. FolderErasureLedger.Read(LedgerFolder).Select(r => r.RequestId)];
        now.ShouldContain(missingRequest);
        now.ShouldContain(waitingRequest);
        now.Count(r => r == done).ShouldBe(1);

        ErasureReplayResult again = await WorkerAsync(sp => ErasureReplay.ReplayAsync(sp.GetRequiredService<IServiceScopeFactory>(), ledger, Ct));
        again.Records.Select(r => r.Outcome).ShouldBe([ReplayedDeletion.AlreadyErased, ReplayedDeletion.AlreadyErased, ReplayedDeletion.AlreadyErased, ReplayedDeletion.NoAccount]);
    }

    private Task DueNowAsync(Guid requestId) =>
        api.ExecuteAsync("update identity.subject_request set verified_at = now() - interval '15 days', due_at = now() - interval '1 second' where id = @i", ("i", requestId));

    private async Task TombstoneAsync(Guid person)
    {
        (await api.ScalarAsync<string>("select status from identity.app_user where id = @u", ("u", person))).ShouldBe("deleted");
        (await api.ScalarAsync<bool>(
            """
            select email is null and password_hash is null and date_of_birth_enc is null and phone_enc is null and deleted_at is not null
                   and user_name = 'deleted-' || replace(id::text, '-', '')
              from identity.app_user where id = @u
            """, ("u", person))).ShouldBeTrue();
        (await CountAsync("select count(*) from identity.app_user_claim where user_id = @u", ("u", person))).ShouldBe(0);
        (await CountAsync("select count(*) from identity.app_user_role where user_id = @u", ("u", person))).ShouldBe(0);
    }

    /// <summary>The erase job for <paramref name="requestId"/>, run as the worker runs it.</summary>
    private Task<bool> EraseAsync(Guid requestId) =>
        WorkerAsync(async sp =>
        {
            JobRecord job = new()
            {
                Id = Guid.CreateVersion7(),
                TenantId = api.Data.TenantId,
                JobType = EraseSubject.JobType,
                Payload = JsonSerializer.Serialize(new EraseSubject(requestId), JsonSerializerOptions.Web),
            };
            await ActivatorUtilities.CreateInstance<EraseSubjectHandler>(sp)
                .ExecuteAsync(new JobExecutionContext(job, new TenantId(api.Data.TenantId), 1), Ct);
            return true;
        });

    /// <summary>
    /// The worker's view: every module on the jobs login, nobody acting, with the API's erasures
    /// (whatever it registers, the worker registers too) and its field cipher.
    /// </summary>
    private async Task<T> WorkerAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        List<Type> erasures;
        await using (AsyncServiceScope api_ = api.Factory.Services.CreateAsyncScope())
        {
            erasures = [.. api_.ServiceProvider.GetServices<ISubjectErasure>().Select(e => e.GetType()).Where(t => t != typeof(IdentitySubjectErasure))];
        }

        string jobs = api.JobsConnection;
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IClock>(SystemClock.Instance);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddBrightTimeDbContext<IdentityDbContext>(jobs, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<PlatformDbContext>(jobs, PlatformDbContext.SchemaName, PlatformDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<DirectoryDbContext>(jobs, DirectoryDbContext.SchemaName, DirectoryDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<OpportunitiesDbContext>(jobs, OpportunitiesDbContext.SchemaName, OpportunitiesDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<EnrollmentDbContext>(jobs, EnrollmentDbContext.SchemaName, EnrollmentDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<AttendanceDbContext>(jobs, AttendanceDbContext.SchemaName, AttendanceDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<LearningDbContext>(jobs, LearningDbContext.SchemaName, LearningDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<CommunityDbContext>(jobs, CommunityDbContext.SchemaName, CommunityDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<NotificationsDbContext>(jobs, NotificationsDbContext.SchemaName, NotificationsDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<WorkforceDbContext>(jobs, WorkforceDbContext.SchemaName, WorkforceDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<LandscapeDbContext>(jobs, LandscapeDbContext.SchemaName, LandscapeDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<AnalyticsDbContext>(jobs, AnalyticsDbContext.SchemaName, AnalyticsDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<IntegrationsDbContext>(jobs, IntegrationsDbContext.SchemaName, IntegrationsDbContext.MigrationsHistoryTable);
        services.AddScoped<IIdentityQueries, IdentityQueries>();
        services.AddScoped(sp => new AuditTrail(sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>()));
        services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
        services.AddSingleton(api.Factory.Services.GetRequiredService<IFieldCipher>());
        services.AddSingleton<IVirusScanner, TestPatternScanner>();
        services.AddScoped<IObjectStore, DatabaseObjectStore>();
        services.AddScoped<IMediaLibrary, MediaLibrary>();
        services.AddSubjectRequestJobs();
        services.AddSingleton<IErasureLedger>(new FolderErasureLedger(LedgerFolder));
        foreach (Type erasure in erasures)
        {
            services.AddScoped(typeof(ISubjectErasure), erasure);
        }

        await using ServiceProvider worker = services.BuildServiceProvider();
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(api.Data.TenantId), TimeZoneInfo.Utc, Locale.English);
        return await work(scope.ServiceProvider);
    }
}

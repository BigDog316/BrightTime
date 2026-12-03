using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BrightTime.Api.Auth;
using BrightTime.Hosting.Auth;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.Modules.Identity.Rights;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Api.Tests;

/// <summary>
/// Requests about one's data (D163): a copy made at once from every module, with encrypted details
/// decrypted, secrets and other people's ids left out, for its asker only and only for a week; a
/// guardian's copy of a child profile; one a day; a recent sign-in. A correction goes on the county's
/// list, is taken on and answered by an organiser who isn't its subject, and its asker is told.
/// And every column in the database that names a person is in a copy or left out on purpose.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class SubjectRequestApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private async Task<(HttpClient Client, Guid User)> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        Guid user = await api.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", email));
        return (ApiFixture.WithBearer(api.Client(), tokens.AccessToken), user);
    }

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        (await JsonAsync(response, status)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);

    private static Dictionary<string, string> Unzip(byte[] zip)
    {
        using ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using StreamReader reader = new(e.Open(), Encoding.UTF8);
            return e.FullName.StartsWith("pictures/", StringComparison.Ordinal) ? "" : reader.ReadToEnd();
        });
    }

    [Fact]
    public async Task A_guardian_gets_a_copy_of_their_child_profiles_data_decrypted_and_nobody_else_can_have_it()
    {
        RequireDatabase();
        (HttpClient guardian, Guid guardianId) = await SignedInAsync(await api.NewAdultAsync("guardian"));
        (HttpClient stranger, _) = await SignedInAsync(await api.NewAdultAsync());
        (HttpClient organiser, _) = await SignedInAsync(Organiser);
        using (guardian)
        using (stranger)
        using (organiser)
        {
            string month = DateTime.UtcNow.AddYears(-9).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            JsonElement made = await JsonAsync(await guardian.PostAsJsonAsync("api/v1/children", new { givenName = "Wren", birthMonth = month, relationship = "parent" }, Ct), HttpStatusCode.Created);
            Guid child = made.GetProperty("id").GetGuid();

            // Not until the link is verified: until then they aren't the child's guardian.
            await ProblemAsync(await guardian.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "export", childId = child }, Ct),
                HttpStatusCode.NotFound, "subject_request.child_not_found");
            (await organiser.PostAsync(Relative($"api/v1/organiser/guardian-links/{made.GetProperty("link").GetProperty("id").GetGuid()}/attest"), null, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.OK);

            await JsonAsync(await guardian.PutAsJsonAsync("api/v1/family-profile", new { householdSize = 2 }, Ct));
            string dob = DateTime.UtcNow.AddYears(-9).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Guid member = (await JsonAsync(await guardian.PostAsJsonAsync("api/v1/family-profile/members",
                new { role = "child", firstName = "Wren", lastName = "Achterberg", dateOfBirth = dob }, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
            await JsonAsync(await guardian.PutAsJsonAsync($"api/v1/family-profile/members/{member}/account", new { userId = child }, Ct));

            JsonElement copy = await JsonAsync(await guardian.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "export", childId = child }, Ct), HttpStatusCode.Created);
            copy.GetProperty("kind").GetString().ShouldBe("export");
            copy.GetProperty("state").GetString().ShouldBe("completed");
            copy.GetProperty("forChild").GetBoolean().ShouldBeTrue();
            copy.GetProperty("subjectName").GetString().ShouldBe("Wren");
            DateTimeOffset until = copy.GetProperty("availableUntil").GetDateTimeOffset();
            until.ShouldBeInRange(DateTimeOffset.UtcNow.AddDays(7).AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(7).AddMinutes(5));
            Guid id = copy.GetProperty("id").GetGuid();

            // One a day, for each asker and person.
            await ProblemAsync(await guardian.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "export", childId = child }, Ct),
                HttpStatusCode.Conflict, "subject_request.too_soon");

            HttpResponseMessage download = await guardian.GetAsync(Relative($"api/v1/me/subject-requests/{id}/copy"), Ct);
            download.StatusCode.ShouldBe(HttpStatusCode.OK);
            download.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
            download.Headers.CacheControl!.NoStore.ShouldBeTrue();
            Dictionary<string, string> files = Unzip(await download.Content.ReadAsByteArrayAsync(Ct));
            files.Keys.ShouldContain("README.txt");
            files.Keys.ShouldContain("record-log.json");
            files.Keys.ShouldContain("account.json");
            files.Keys.ShouldContain("household.json");
            files["README.txt"].ShouldContain("child profile in your care");

            // The child's part of the household, names and date of birth decrypted.
            JsonElement household = JsonDocument.Parse(files["household.json"]).RootElement;
            JsonElement wren = household.GetProperty("members").EnumerateArray().Single();
            wren.GetProperty("first_name").GetString().ShouldBe("Wren");
            wren.GetProperty("last_name").GetString().ShouldBe("Achterberg");
            wren.GetProperty("date_of_birth").GetString().ShouldBe(dob);
            wren.GetProperty("is_you").GetBoolean().ShouldBeTrue();
            household.GetProperty("households").EnumerateArray().Single().GetProperty("you_own_it").GetBoolean().ShouldBeFalse();
            household.GetProperty("contacts").GetArrayLength().ShouldBe(0, "a member who doesn't own the household doesn't get its contacts");
            JsonElement account = JsonDocument.Parse(files["account.json"]).RootElement;
            account.GetProperty("names").EnumerateArray().ShouldContain(n => n.GetProperty("value").GetString() == "Wren");
            account.GetProperty("guardian_links").EnumerateArray().Single().GetProperty("you_are").GetString().ShouldBe("child");

            // No secrets, no ciphertext, no other person's account id, anywhere in it.
            string all = string.Join('\n', files.Values);
            all.ShouldNotContain(guardianId.ToString(), Case.Insensitive);
            all.ShouldNotContain("\"password_hash\"");
            all.ShouldNotContain("\"security_stamp\"");
            all.ShouldNotContain("_enc\"");
            all.ShouldNotContain("\"tenant_id\"");
            all.ShouldNotContain("\\\\x");

            // Its asker only; audited; its removal booked for when its week is up.
            await ProblemAsync(await stranger.GetAsync(Relative($"api/v1/me/subject-requests/{id}/copy"), Ct), HttpStatusCode.NotFound, "subject_request.no_copy");
            (await stranger.GetFromJsonAsync<JsonElement>("api/v1/me/subject-requests", Ct)).GetArrayLength().ShouldBe(0);
            (await api.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'identity.subject_request.copied' and @c = any(subject_ids)", ("c", child))).ShouldBe(1);
            (await api.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'identity.subject_request.downloaded' and @r = any(subject_ids)", ("r", id))).ShouldBe(1);
            (await api.ScalarAsync<long>("select count(*) from platform.job where job_type = 'identity.subject_copy_expires' and unique_key = @k and run_after = @u",
                ("k", $"identity.subject_copy_expires:{id:N}"), ("u", until))).ShouldBe(1);

            // When its time comes the worker removes the file; the request stays, as a record.
            await api.ExecuteAsync("update identity.subject_request set artifact_expires_at = now() - interval '1 second' where id = @i", ("i", id));
            await ProblemAsync(await guardian.GetAsync(Relative($"api/v1/me/subject-requests/{id}/copy"), Ct), HttpStatusCode.NotFound, "subject_request.no_copy");
            (await WorkerAsync(sp => sp.GetRequiredService<SubjectRequests>().ExpireAsync(id, Ct))).ShouldBeTrue();
            (await WorkerAsync(sp => sp.GetRequiredService<SubjectRequests>().ExpireAsync(id, Ct))).ShouldBeFalse("once is enough");

            (await api.ScalarAsync<bool>("select artifact is null from identity.subject_request where id = @i", ("i", id))).ShouldBeTrue();
            JsonElement listed = (await guardian.GetFromJsonAsync<JsonElement>("api/v1/me/subject-requests", Ct)).EnumerateArray().Single();
            listed.GetProperty("availableUntil").ValueKind.ShouldBe(JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task A_person_gets_their_own_copy_only_with_a_recent_sign_in()
    {
        RequireDatabase();
        string email = await api.NewAdultAsync("copy");
        (HttpClient adult, Guid user) = await SignedInAsync(email);
        using (adult)
        {
            using HttpClient stale = ApiFixture.WithBearer(api.Client(), await TokenAsync(user, DateTimeOffset.UtcNow.AddHours(-1)));
            (await stale.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "export" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await stale.GetAsync(Relative("api/v1/me/subject-requests"), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, "listing them needs no step-up");

            await ProblemAsync(await adult.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "delete" }, Ct), HttpStatusCode.BadRequest, "subject_request.kind");
            JsonElement copy = await JsonAsync(await adult.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "export" }, Ct), HttpStatusCode.Created);
            copy.GetProperty("forChild").GetBoolean().ShouldBeFalse();
            Guid id = copy.GetProperty("id").GetGuid();
            (await stale.GetAsync(Relative($"api/v1/me/subject-requests/{id}/copy"), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

            Dictionary<string, string> files = Unzip(await (await adult.GetAsync(Relative($"api/v1/me/subject-requests/{id}/copy"), Ct)).Content.ReadAsByteArrayAsync(Ct));
            JsonElement account = JsonDocument.Parse(files["account.json"]).RootElement.GetProperty("account").EnumerateArray().Single();
            account.GetProperty("email").GetString().ShouldBe(email);
            account.GetProperty("account_kind").GetString().ShouldBe("adult");
            account.TryGetProperty("password_hash", out _).ShouldBeFalse();
            JsonDocument.Parse(files["account.json"]).RootElement.GetProperty("requests_about_your_data").GetArrayLength().ShouldBe(0, "a copy is made before it's kept");
            files["README.txt"].ShouldNotContain("child profile");
        }
    }

    [Fact]
    public async Task A_correction_goes_on_the_countys_list_and_its_asker_reads_the_answer()
    {
        RequireDatabase();
        (HttpClient adult, Guid user) = await SignedInAsync(await api.NewAdultAsync("correct"));
        (HttpClient organiser, Guid organiserId) = await SignedInAsync(Organiser);
        using (adult)
        using (organiser)
        {
            await ProblemAsync(await adult.PostAsJsonAsync("api/v1/me/subject-requests", new { kind = "correct", details = "wrong" }, Ct),
                HttpStatusCode.BadRequest, "subject_request.details");
            JsonElement asked = await JsonAsync(await adult.PostAsJsonAsync("api/v1/me/subject-requests",
                new { kind = "correct", details = "My household size says 4; it should be 3." }, Ct), HttpStatusCode.Created);
            Guid id = asked.GetProperty("id").GetGuid();
            asked.GetProperty("state").GetString().ShouldBe("received");
            asked.GetProperty("dueAt").GetDateTimeOffset().ShouldBeInRange(DateTimeOffset.UtcNow.AddDays(30).AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30).AddMinutes(5));

            // The organisers who answer them are told.
            (await api.ScalarAsync<long>(
                """
                select count(*) from platform.outbox_message
                 where message_type = 'platform.notification.requested' and payload->>'kind' = 'subject_request'
                   and payload->>'dedupeKey' = @k
                """, ("k", $"subject_request.received:{id:N}:{organiserId:N}"))).ShouldBe(1);

            // Only they see the list.
            await ProblemAsync(await adult.GetAsync(Relative("api/v1/organiser/subject-requests"), Ct), HttpStatusCode.Forbidden, "subject_request.forbidden");
            JsonElement item = (await organiser.GetFromJsonAsync<JsonElement>("api/v1/organiser/subject-requests", Ct)).EnumerateArray()
                .Single(r => r.GetProperty("id").GetGuid() == id);
            item.GetProperty("requester").GetString()!.ShouldStartWith("correct-");
            item.GetProperty("details").GetString().ShouldBe("My household size says 4; it should be 3.");
            item.GetProperty("overdue").GetBoolean().ShouldBeFalse();
            item.GetProperty("taken").GetBoolean().ShouldBeFalse();

            (await organiser.PostAsync(Relative($"api/v1/organiser/subject-requests/{id}/take"), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            await ProblemAsync(await organiser.PostAsync(Relative($"api/v1/organiser/subject-requests/{id}/take"), null, Ct), HttpStatusCode.Conflict, "subject_request.not_open");
            await ProblemAsync(await organiser.PostAsJsonAsync($"api/v1/organiser/subject-requests/{id}/complete", new { note = "" }, Ct), HttpStatusCode.BadRequest, "subject_request.note");
            (await organiser.PostAsJsonAsync($"api/v1/organiser/subject-requests/{id}/complete", new { note = "Household size is now 3." }, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.NoContent);

            JsonElement mine = (await adult.GetFromJsonAsync<JsonElement>("api/v1/me/subject-requests", Ct)).EnumerateArray().Single();
            mine.GetProperty("state").GetString().ShouldBe("completed");
            mine.GetProperty("note").GetString().ShouldBe("Household size is now 3.");
            (await api.ScalarAsync<long>(
                "select count(*) from platform.outbox_message where message_type = 'platform.notification.requested' and payload->>'dedupeKey' = @k",
                ("k", $"subject_request.completed:{id:N}"))).ShouldBe(1);
            await ProblemAsync(await adult.PostAsync(Relative($"api/v1/me/subject-requests/{id}/withdraw"), null, Ct), HttpStatusCode.Conflict, "subject_request.not_open");
            (await api.ScalarAsync<long>("select count(*) from platform.audit_event where @r = any(subject_ids) and @u = any(subject_ids)", ("r", id), ("u", user)))
                .ShouldBe(3, "asked, taken, completed");

            // A request about the organiser is answered by someone else, and the asker can withdraw one still open.
            Guid own = (await JsonAsync(await organiser.PostAsJsonAsync("api/v1/me/subject-requests",
                new { kind = "correct", details = "My title should read Network Organiser." }, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
            (await organiser.GetFromJsonAsync<JsonElement>("api/v1/organiser/subject-requests", Ct)).EnumerateArray()
                .Single(r => r.GetProperty("id").GetGuid() == own).GetProperty("own").GetBoolean().ShouldBeTrue();
            await ProblemAsync(await organiser.PostAsync(Relative($"api/v1/organiser/subject-requests/{own}/take"), null, Ct), HttpStatusCode.Forbidden, "subject_request.own");
            (await organiser.PostAsync(Relative($"api/v1/me/subject-requests/{own}/withdraw"), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await organiser.GetFromJsonAsync<JsonElement>("api/v1/organiser/subject-requests", Ct)).EnumerateArray()
                .ShouldNotContain(r => r.GetProperty("id").GetGuid() == own, "withdrawn ones leave the open list");
            (await organiser.GetFromJsonAsync<JsonElement>("api/v1/organiser/subject-requests?all=true", Ct)).EnumerateArray()
                .Single(r => r.GetProperty("id").GetGuid() == own).GetProperty("state").GetString().ShouldBe("withdrawn");
        }
    }

    [Fact]
    public async Task Every_column_that_names_a_person_is_in_a_copy_or_left_out_on_purpose()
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
        List<ISubjectData> modules = [.. scope.ServiceProvider.GetServices<ISubjectData>()];
        modules.Select(m => m.Name).ShouldBeUnique();
        HashSet<string> covered = [.. modules.SelectMany(m => m.Covers)];
        HashSet<string> leftOut = [.. modules.SelectMany(m => m.LeftOut.Keys)];
        covered.Intersect(leftOut).ShouldBeEmpty("a column is either read or left out, not both");

        HashSet<string> decided = [.. covered.Union(leftOut)];
        inDatabase.Except(decided).Order().ShouldBeEmpty("say whether a person's copy reads these, or why not");
        decided.Except(inDatabase).Order().ShouldBeEmpty("these aren't in the database any more");
        modules.SelectMany(m => m.LeftOut.Values).ShouldAllBe(reason => reason.Length > 20);
    }

    [Fact]
    public void A_copy_keeps_no_secret_or_account_id_whatever_a_query_selects()
    {
        string[] dropped = ["tenant_id", "password_hash", "security_stamp", "concurrency_stamp", "phone_blind_index", "phone_key_id", "recipient_salt",
            "normalized_email", "user_id", "sender_user_id", "decided_by", "screen_result", "idempotency_key", "phone_enc"];
        dropped.ShouldAllBe(name => !SubjectRows.Keeps(name));
        string[] kept = ["id", "email", "body", "first_name", "created_at", "household_size", "note"];
        kept.ShouldAllBe(name => SubjectRows.Keeps(name));
    }

    /// <summary>The worker's view: the Identity module on the jobs login, nobody acting.</summary>
    private async Task<T> WorkerAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IClock>(SystemClock.Instance);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddBrightTimeDbContext<IdentityDbContext>(api.JobsConnection, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
        services.AddScoped<IIdentityQueries, IdentityQueries>();
        services.AddScoped(sp => new AuditTrail(sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>()));
        services.AddSubjectRequestJobs();
        await using ServiceProvider worker = services.BuildServiceProvider();
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(api.Data.TenantId), TimeZoneInfo.Utc, Locale.English);
        return await work(scope.ServiceProvider);
    }

    private async Task<string> TokenAsync(Guid user, DateTimeOffset authenticatedAt)
    {
        await using AsyncServiceScope scope = api.Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>()
            .SetTenant(new TenantId(api.Data.TenantId), TimeZoneInfo.Utc, Locale.English);
        ClaimsPrincipal principal = (await scope.ServiceProvider.GetRequiredService<BrightTimePrincipalFactory>()
            .CreateAsync(new TenantId(api.Data.TenantId), new UserId(user), new AuthenticationEvent(AuthenticationMethods.Password, authenticatedAt), Ct))!;
        return scope.ServiceProvider.GetRequiredService<AccessTokens>().Issue(principal, new Uri("https://kettle.localhost/"), DateTimeOffset.UtcNow).Token;
    }
}

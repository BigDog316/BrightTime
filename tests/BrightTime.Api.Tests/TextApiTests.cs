using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Notifications.Texts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using BrightTime.TestDoubles;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Api.Tests;

/// <summary>
/// Reminders by text through the API (D188): a phone added with a code texted to it and kept
/// encrypted, the reminders chosen, the phone removed; the limits on codes; and Twilio's
/// callbacks, believed only by signature.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class TextApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private Task SwitchAsync(bool on) => api.ExecuteAsync(
        """
        insert into platform.feature_flag (tenant_id, key, is_enabled) values (@t, 'notify.texts', @on)
        on conflict (tenant_id, key) do update set is_enabled = excluded.is_enabled
        """, ("t", api.Data.TenantId), ("on", on));

    private async Task<(HttpClient Client, Guid Id)> NewPersonAsync()
    {
        string email = await api.NewAdultAsync("texts");
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return (ApiFixture.WithBearer(api.Client(), tokens.AccessToken), await api.RegisteredIdAsync(email));
    }

    /// <summary>A number of the test's own, so the per-number limit is never another test's.</summary>
    private static (string Typed, string E164) NewNumber()
    {
        string last = RandomNumberGenerator.GetInt32(0, 10_000).ToString("D4", CultureInfo.InvariantCulture);
        string exchange = RandomNumberGenerator.GetInt32(200, 1000).ToString(CultureInfo.InvariantCulture);
        return ($"(518) {exchange}-{last}", $"+1518{exchange}{last}");
    }

    private static async Task<string?> ProblemAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("type").GetString();

    /// <summary>Runs the queued status reports for a text on the worker's login, in the order they came, and clears them.</summary>
    private async Task<int> RunStatusJobsAsync(string sid)
    {
        List<(Guid Id, Guid Tenant, string Payload)> queued = [];
        await using (Npgsql.NpgsqlConnection connection = new(api.Connection))
        {
            await connection.OpenAsync(Ct);
            await using Npgsql.NpgsqlCommand select = new(
                "select id, tenant_id, payload::text from platform.job where job_type = @t and state = 'ready' and payload->>'providerRef' = @r order by id", connection);
            select.Parameters.AddWithValue("t", TextStatusJob.JobType);
            select.Parameters.AddWithValue("r", sid);
            await using Npgsql.NpgsqlDataReader reader = await select.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                queued.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
            }
        }

        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IClock>(SystemClock.Instance);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddBrightTimeDbContext<NotificationsDbContext>(api.JobsConnection, NotificationsDbContext.SchemaName, NotificationsDbContext.MigrationsHistoryTable);
        services.AddScoped<TextStatusJob>();
        await using ServiceProvider worker = services.BuildServiceProvider();
        foreach ((Guid id, Guid tenant, string payload) in queued)
        {
            await using AsyncServiceScope scope = worker.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
            await scope.ServiceProvider.GetRequiredService<TextStatusJob>().ExecuteAsync(
                new JobExecutionContext(new JobRecord { Id = id, TenantId = tenant, JobType = TextStatusJob.JobType, Payload = payload }, new TenantId(tenant), 1), Ct);
            await api.ExecuteAsync("delete from platform.job where id = @id", ("id", id));
        }

        return queued.Count;
    }

    [Fact]
    public async Task A_phone_is_added_with_a_texted_code_kept_encrypted_and_removed()
    {
        RequireDatabase();
        (HttpClient me, Guid id) = await NewPersonAsync();
        using HttpClient owned = me;
        (string typed, string number) = NewNumber();

        // Switched off, nothing is offered and no code goes.
        await SwitchAsync(false);
        (await me.GetFromJsonAsync<JsonElement>("api/v1/me/texts", Ct)).GetProperty("offered").GetBoolean().ShouldBeFalse();
        HttpResponseMessage off = await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = typed, termsHash = TextTerms.HashHex }, Ct);
        off.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await SwitchAsync(true);

        JsonElement before = await me.GetFromJsonAsync<JsonElement>("api/v1/me/texts", Ct);
        before.GetProperty("offered").GetBoolean().ShouldBeTrue();
        before.GetProperty("eligibility").GetString().ShouldBe("allowed");
        before.GetProperty("phone").ValueKind.ShouldBe(JsonValueKind.Null);
        before.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("kind").GetString()).ShouldBe(["deadline_reminder", "session_reminder"]);
        before.GetProperty("choices").EnumerateArray().ShouldAllBe(c => !c.GetProperty("enabled").GetBoolean());
        before.GetProperty("terms").GetProperty("hash").GetString().ShouldBe(TextTerms.HashHex);

        // The terms shown must be the terms agreed to, and the number a US one.
        HttpResponseMessage stale = await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = typed, termsHash = "00" }, Ct);
        stale.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemAsync(stale)).ShouldBe("urn:brighttime:problem:texts.terms_stale");
        HttpResponseMessage foreign = await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = "+44 20 7946 0958", termsHash = TextTerms.HashHex }, Ct);
        foreign.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemAsync(foreign)).ShouldBe("urn:brighttime:problem:texts.phone");

        HttpResponseMessage sent = await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = typed, termsHash = TextTerms.HashHex }, Ct);
        sent.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        DateTimeOffset expires = (await sent.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("expiresAt").GetDateTimeOffset();
        expires.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(9));
        string code = api.Texts.LastCodeTo(number);
        code.Length.ShouldBe(6);
        // Only the code's keyed hash is kept, never the code or the number.
        (await api.ScalarAsync<long>("select count(*) from notify.phone_verification where user_id = @u and verified_at is null", ("u", id))).ShouldBe(1);

        string wrong = ((int.Parse(code, CultureInfo.InvariantCulture) + 1) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        HttpResponseMessage miss = await me.PostAsJsonAsync("api/v1/me/texts/phone/confirm", new { phone = typed, code = wrong }, Ct);
        miss.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ProblemAsync(miss)).ShouldBe("urn:brighttime:problem:texts.code_wrong");
        (await api.ScalarAsync<int>("select attempts::int from notify.phone_verification where user_id = @u", ("u", id))).ShouldBe(1);

        HttpResponseMessage confirmed = await me.PostAsJsonAsync("api/v1/me/texts/phone/confirm", new { phone = number, code = code[..3] + " " + code[3..] }, Ct);
        confirmed.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonElement mine = await confirmed.Content.ReadFromJsonAsync<JsonElement>(Ct);
        mine.GetProperty("phone").GetString().ShouldBe("••• ••• " + number[^4..]);
        mine.GetProperty("choices").EnumerateArray().ShouldAllBe(c => c.GetProperty("enabled").GetBoolean());

        // Encrypted on the account with its keyed hash, confirmed, the terms agreed to on record.
        string sealedHex = await api.ScalarAsync<string>("select encode(phone_enc, 'hex') from identity.app_user where id = @u and phone_confirmed", ("u", id));
        sealedHex.ShouldNotContain(Convert.ToHexStringLower(Encoding.UTF8.GetBytes(number[2..])));
        (await api.ScalarAsync<int>("select length(phone_blind_index) from identity.app_user where id = @u", ("u", id))).ShouldBe(32);
        (await api.ScalarAsync<string>("select document_version from identity.consent_record where user_id = @u and document_kind = 'sms_terms' and document_hash = decode(@h, 'hex')",
            ("u", id), ("h", TextTerms.HashHex))).ShouldBe(TextTerms.Version);
        (await api.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'account.phone_confirmed' and @u = any(subject_ids)", ("u", id))).ShouldBe(1);

        // A used code doesn't work twice.
        HttpResponseMessage again = await me.PostAsJsonAsync("api/v1/me/texts/phone/confirm", new { phone = typed, code }, Ct);
        (await ProblemAsync(again)).ShouldBe("urn:brighttime:problem:texts.code_expired");

        HttpResponseMessage chose = await me.PutAsJsonAsync("api/v1/me/texts", new { choices = new[] { new { kind = "deadline_reminder", enabled = false } } }, Ct);
        chose.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonElement chosen = await chose.Content.ReadFromJsonAsync<JsonElement>(Ct);
        chosen.GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("enabled").GetBoolean()).ShouldBe([false, true]);
        HttpResponseMessage unknown = await me.PutAsJsonAsync("api/v1/me/texts", new { choices = new[] { new { kind = "new_message", enabled = true } } }, Ct);
        (await ProblemAsync(unknown)).ShouldBe("urn:brighttime:problem:texts.unknown_kind");

        (await me.DeleteAsync(new Uri("api/v1/me/texts/phone", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        JsonElement gone = await me.GetFromJsonAsync<JsonElement>("api/v1/me/texts", Ct);
        gone.GetProperty("phone").ValueKind.ShouldBe(JsonValueKind.Null);
        gone.GetProperty("choices").EnumerateArray().ShouldAllBe(c => !c.GetProperty("enabled").GetBoolean());
        (await api.ScalarAsync<bool>("select phone_enc is null and phone_blind_index is null and not phone_confirmed from identity.app_user where id = @u", ("u", id))).ShouldBeTrue();
        (await api.ScalarAsync<long>("select count(*) from notify.preference where user_id = @u and channel = 'sms'", ("u", id))).ShouldBe(0);
        (await me.DeleteAsync(new Uri("api/v1/me/texts/phone", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        HttpResponseMessage nothing = await me.PutAsJsonAsync("api/v1/me/texts", new { choices = new[] { new { kind = "session_reminder", enabled = true } } }, Ct);
        (await ProblemAsync(nothing)).ShouldBe("urn:brighttime:problem:texts.no_phone");
    }

    [Fact]
    public async Task Codes_are_limited_and_a_teenager_whose_guardian_manages_consents_needs_their_agreement()
    {
        RequireDatabase();
        await SwitchAsync(true);
        (HttpClient me, Guid id) = await NewPersonAsync();
        using HttpClient owned = me;
        (string typed, _) = NewNumber();

        for (int i = 0; i < 3; i++)
        {
            (await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = typed, termsHash = TextTerms.HashHex }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        HttpResponseMessage fourth = await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = typed, termsHash = TextTerms.HashHex }, Ct);
        fourth.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await ProblemAsync(fourth)).ShouldBe("urn:brighttime:problem:texts.too_many_codes");

        // Five wrong tries spend a code.
        (await api.ScalarAsync<int>("update notify.phone_verification set attempts = 5 where user_id = @u; select 1;", ("u", id))).ShouldBe(1);
        HttpResponseMessage spent = await me.PostAsJsonAsync("api/v1/me/texts/phone/confirm", new { phone = typed, code = "123456" }, Ct);
        spent.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await ProblemAsync(spent)).ShouldBe("urn:brighttime:problem:texts.code_attempts");

        // A teenager with a verified guardian: texts wait for the guardian's agreement to messages.
        (HttpClient teen, Guid teenId) = await NewPersonAsync();
        using HttpClient ownedTeen = teen;
        DateOnly born = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-15);
        await api.ExecuteAsync(
            """
            update identity.app_user set account_kind = 'youth', birth_month = @b, age_band = '15_17' where id = @y;
            insert into identity.guardian_link (id, tenant_id, guardian_user_id, child_user_id, relationship, status, verification_method, verified_at)
            values (gen_random_uuid(), @t, @g, @y, 'parent', 'verified', 'org_attested', now());
            """, ("b", new DateOnly(born.Year, born.Month, 1)), ("y", teenId), ("t", api.Data.TenantId), ("g", id));
        (await teen.GetFromJsonAsync<JsonElement>("api/v1/me/texts", Ct)).GetProperty("eligibility").GetString().ShouldBe("needs_guardian");
        (string teenTyped, _) = NewNumber();
        HttpResponseMessage refused = await teen.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = teenTyped, termsHash = TextTerms.HashHex }, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemAsync(refused)).ShouldBe("urn:brighttime:problem:texts.needs_guardian");
    }

    [Fact]
    public async Task Twilio_callbacks_are_believed_only_signed_and_stop_and_start_follow_the_number()
    {
        RequireDatabase();
        await SwitchAsync(true);
        (HttpClient me, Guid id) = await NewPersonAsync();
        using HttpClient owned = me;
        (string typed, string number) = NewNumber();
        using HttpClient twilio = api.Client();

        async Task<HttpResponseMessage> CallbackAsync(string path, Dictionary<string, string> fields, bool signed = true)
        {
            Uri url = new($"https://{ApiFixture.Host}/api/v1/webhooks/sms/twilio/{path}");
            using FormUrlEncodedContent content = new(fields);
            using HttpRequestMessage request = new(HttpMethod.Post, url) { Content = content };
            request.Headers.Add("X-Twilio-Signature", signed ? FakeSmsSender.Sign(url, [.. fields]) : "bm90IGEgc2lnbmF0dXJl");
            return await twilio.SendAsync(request, Ct);
        }

        // Unsigned, or signed for other words, is refused and changes nothing.
        Dictionary<string, string> stop = new() { ["From"] = number, ["Body"] = "Stop", ["OptOutType"] = "STOP" };
        (await CallbackAsync("inbound", stop, signed: false)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = typed, termsHash = TextTerms.HashHex }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        // STOP: the number gets no more codes, nor anything else.
        HttpResponseMessage stopped = await CallbackAsync("inbound", stop);
        stopped.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await stopped.Content.ReadAsStringAsync(Ct)).ShouldContain("<Response></Response>");
        HttpResponseMessage refused = await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = typed, termsHash = TextTerms.HashHex }, Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemAsync(refused)).ShouldBe("urn:brighttime:problem:texts.stopped");

        // START takes it off the list again.
        (await CallbackAsync("inbound", new() { ["From"] = number, ["Body"] = "START", ["OptOutType"] = "START" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = typed, termsHash = TextTerms.HashHex }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        // A number Twilio says replied STOP, though we never heard it: on the list from then on.
        (string otherTyped, string other) = NewNumber();
        api.Texts.OptedOut[other] = true;
        HttpResponseMessage optedOut = await me.PostAsJsonAsync("api/v1/me/texts/phone", new { phone = otherTyped, termsHash = TextTerms.HashHex }, Ct);
        (await ProblemAsync(optedOut)).ShouldBe("urn:brighttime:problem:texts.stopped");
        (await api.ScalarAsync<long>("select count(*) from notify.suppression_list where tenant_id = @t and channel = 'sms' and reason = 'stop_reply'", ("t", api.Data.TenantId)))
            .ShouldBeGreaterThanOrEqualTo(1);

        // What became of a text moves its delivery forward, and never back from delivered.
        Guid delivery = Guid.CreateVersion7();
        string sid = "SM" + Guid.NewGuid().ToString("N");
        await api.ExecuteAsync(
            """
            insert into notify.delivery (id, tenant_id, user_id, channel, address_hash, provider, provider_ref, state, sent_at)
            values (@d, @t, @u, 'sms', '\x00', 'twilio', @sid, 'sent', now())
            """, ("d", delivery), ("t", api.Data.TenantId), ("u", id), ("sid", sid));
        (await CallbackAsync("status", new() { ["MessageSid"] = sid, ["MessageStatus"] = "delivered" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CallbackAsync("status", new() { ["MessageSid"] = sid, ["MessageStatus"] = "failed", ["ErrorCode"] = "30003" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CallbackAsync("status", new() { ["MessageSid"] = sid, ["MessageStatus"] = "sent" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        // Nothing changes in the request: the worker applies them.
        (await api.ScalarAsync<string>("select state from notify.delivery where id = @d", ("d", delivery))).ShouldBe("sent");
        (await RunStatusJobsAsync(sid)).ShouldBe(2, "a status that changes nothing (sent) isn't queued");
        (await api.ScalarAsync<string>("select state || ' ' || (delivered_at is not null)::text from notify.delivery where id = @d", ("d", delivery))).ShouldBe("delivered true");
    }
}

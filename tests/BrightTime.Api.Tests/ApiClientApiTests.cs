using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrightTime.Api.Public;
using BrightTime.Modules.Integrations.Traffic;
using BrightTime.Modules.Platform.Clients;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.Api.Tests;

/// <summary>
/// Partners' keys on the public API (D149). The county's organiser makes a key for programs only,
/// from one site, at three calls a minute: it's shown once, and only its secret's hash is kept. The
/// key reads programs and what the tenant is, and nothing else (organisations, the showcase); a
/// browser on another site is refused; a fourth call in the minute is held back. A key that's
/// wrong, from another secret, rotated away, disabled or revoked is refused; anonymous calls go on
/// as before. Every call is counted for the traffic page. Someone else can't manage keys, and the
/// schema refuses a scope that would reach a young person. A key works through its last day (D205).
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class ApiClientApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";
    private const string Site = "https://library.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private async Task<HttpClient> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        (await JsonAsync(response, status)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);

    private async Task<HttpResponseMessage> CallAsync(string path, string? key, string? origin = null)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri("api/v1/public/" + path, UriKind.Relative));
        if (key is not null)
        {
            request.Headers.Add(ApiKeyMiddleware.Header, key);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        using HttpClient client = api.Client();
        return await client.SendAsync(request, Ct);
    }

    private static async Task<(Guid Id, string ClientId, string Key)> MakeAsync(HttpClient organiser, string name, string[] scopes, int rate, string[]? origins = null)
    {
        HttpResponseMessage made = await organiser.PostAsJsonAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative),
            new { name, contactEmail = "dev@library.example.org", scopes, ratePerMinute = rate, allowedOrigins = origins ?? [] }, Ct);
        made.Headers.CacheControl!.NoStore.ShouldBeTrue();
        JsonElement issued = await JsonAsync(made, HttpStatusCode.Created);
        JsonElement client = issued.GetProperty("client");
        return (client.GetProperty("id").GetGuid(), client.GetProperty("clientId").GetString()!, issued.GetProperty("key").GetString()!);
    }

    private async Task<JsonElement> RowAsync(HttpClient organiser, Guid id)
    {
        await api.Factory.Services.GetRequiredService<ApiTrafficFlusher>().FlushAsync(Ct);
        JsonElement page = await JsonAsync(await organiser.GetAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative), Ct));
        return page.GetProperty("clients").EnumerateArray().Single(r => r.GetProperty("client").GetProperty("id").GetGuid() == id);
    }

    [Fact]
    public async Task A_key_reads_what_its_scopes_name_from_its_site_at_its_rate_and_is_counted()
    {
        RequireDatabase();
        HttpClient organiser = await SignedInAsync(Organiser);
        (Guid id, string clientId, string key) = await MakeAsync(organiser, "Library finder " + ApiFixture.Letters(), ["listings.read"], 3, [Site + "/"]);

        // Shown once, kept only as the secret's hash.
        clientId.ShouldMatch("^bt[0-9a-f]{16}$");
        key.ShouldStartWith(clientId + ".");
        string secret = key[(clientId.Length + 1)..];
        secret.Length.ShouldBe(43);
        (await api.ScalarAsync<bool>("select secret_hash = @h from platform.api_client where id = @id",
            ("h", SHA256.HashData(Encoding.UTF8.GetBytes(secret))), ("id", id))).ShouldBeTrue();
        (await api.ScalarAsync<string>("select array_to_string(allowed_origins, ',') from platform.api_client where id = @id", ("id", id))).ShouldBe(Site);
        (await api.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'platform.api_client.created' and @id = any(subject_ids)", ("id", id))).ShouldBe(1);

        HttpResponseMessage listings = await CallAsync("listings", key);
        listings.StatusCode.ShouldBe(HttpStatusCode.OK);
        listings.Headers.GetValues(ApiKeyMiddleware.LimitHeader).Single().ShouldBe("3");
        (await CallAsync("tenant", key)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ProblemAsync(await CallAsync("organisations/anything", key), HttpStatusCode.Forbidden, "api_client.scope");
        await ProblemAsync(await CallAsync("showcase", key), HttpStatusCode.Forbidden, "api_client.scope");
        await ProblemAsync(await CallAsync("listings", key, "https://elsewhere.example.org"), HttpStatusCode.Forbidden, "api_client.origin");
        (await CallAsync("listings", key, Site)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // The fourth call it was let through this minute is held back; anonymous calls aren't.
        HttpResponseMessage held = await CallAsync("listings", key);
        held.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        held.Headers.RetryAfter.ShouldNotBeNull();
        (await CallAsync("listings", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonElement row = await RowAsync(organiser, id);
        JsonElement day = row.GetProperty("lastDay");
        day.GetProperty("requests").GetInt64().ShouldBe(7);
        day.GetProperty("refused").GetInt64().ShouldBe(3);
        day.GetProperty("throttled").GetInt64().ShouldBe(1);
        (await api.ScalarAsync<long>(
            "select coalesce(sum(request_count), 0) from integration.api_request_metric where api_client_id = @id and endpoint = '/api/v1/public/listings' and status_class = 2",
            ("id", id))).ShouldBe(2);
        row.GetProperty("client").TryGetProperty("secretHash", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task A_wrong_rotated_disabled_or_revoked_key_is_refused()
    {
        RequireDatabase();
        HttpClient organiser = await SignedInAsync(Organiser);
        (Guid id, string clientId, string key) = await MakeAsync(organiser, "Parks app " + ApiFixture.Letters(), ["listings.read", "geography.read"], 100);
        (await CallAsync("neighbourhoods", key)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await ProblemAsync(await CallAsync("listings", "not-a-key"), HttpStatusCode.Unauthorized, "api_client.invalid");
        await ProblemAsync(await CallAsync("listings", clientId + ".somebody-elses-secret"), HttpStatusCode.Unauthorized, "api_client.invalid");
        await ProblemAsync(await CallAsync("listings", "bt0000000000000000.x"), HttpStatusCode.Unauthorized, "api_client.invalid");

        // Rotating issues a new key; the old one stops at once.
        HttpResponseMessage rotated = await organiser.PostAsync(new Uri($"api/v1/organiser/api-clients/{id}/rotate", UriKind.Relative), null, Ct);
        string fresh = (await JsonAsync(rotated)).GetProperty("key").GetString()!;
        fresh.ShouldStartWith(clientId + ".");
        fresh.ShouldNotBe(key);
        await ProblemAsync(await CallAsync("listings", key), HttpStatusCode.Unauthorized, "api_client.invalid");
        (await CallAsync("listings", fresh)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await organiser.PostAsync(new Uri($"api/v1/organiser/api-clients/{id}/disable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ProblemAsync(await CallAsync("listings", fresh), HttpStatusCode.Unauthorized, "api_client.invalid");
        (await organiser.PostAsync(new Uri($"api/v1/organiser/api-clients/{id}/enable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CallAsync("listings", fresh)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Changing what it reads takes effect at once, the key unchanged.
        (await organiser.PutAsJsonAsync(new Uri($"api/v1/organiser/api-clients/{id}", UriKind.Relative),
            new { name = "Parks app", scopes = new[] { "geography.read" }, ratePerMinute = 100 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ProblemAsync(await CallAsync("listings", fresh), HttpStatusCode.Forbidden, "api_client.scope");
        (await CallAsync("neighbourhoods", fresh)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await organiser.PostAsync(new Uri($"api/v1/organiser/api-clients/{id}/revoke", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ProblemAsync(await CallAsync("neighbourhoods", fresh), HttpStatusCode.Unauthorized, "api_client.invalid");
        (await api.ScalarAsync<bool>("select secret_hash is null and not is_enabled from platform.api_client where id = @id", ("id", id))).ShouldBeTrue();
        await ProblemAsync(await organiser.PostAsync(new Uri($"api/v1/organiser/api-clients/{id}/enable", UriKind.Relative), null, Ct), HttpStatusCode.Conflict, "api_client.revoked");
        await ProblemAsync(await organiser.PostAsync(new Uri($"api/v1/organiser/api-clients/{id}/rotate", UriKind.Relative), null, Ct), HttpStatusCode.Conflict, "api_client.revoked");
        await ProblemAsync(await organiser.PostAsync(new Uri($"api/v1/organiser/api-clients/{Guid.NewGuid()}/disable", UriKind.Relative), null, Ct), HttpStatusCode.NotFound, "api_client.not_found");
        (await api.ScalarAsync<long>(
            "select count(*) from platform.audit_event where @id = any(subject_ids) and action in ('platform.api_client.rotated', 'platform.api_client.changed', 'platform.api_client.revoked')",
            ("id", id))).ShouldBe(5);

        (await CallAsync("listings", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_key_works_through_its_last_day_and_again_with_a_later_one()
    {
        RequireDatabase();
        HttpClient organiser = await SignedInAsync(Organiser);
        string name = "Museum guide " + ApiFixture.Letters();
        (Guid id, string clientId, string key) = await MakeAsync(organiser, name, ["listings.read"], 100);
        DateOnly today = DateOnly.ParseExact(await api.ScalarAsync<string>(
            "select to_char((now() at time zone t.timezone)::date, 'YYYY-MM-DD') from platform.api_client c join platform.tenant t on t.id = c.tenant_id where c.id = @id",
            ("id", id)), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Uri self = new($"api/v1/organiser/api-clients/{id}", UriKind.Relative);
        object With(DateOnly? last) => new { name, scopes = new[] { "listings.read" }, ratePerMinute = 100, expiresOn = last?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) };

        // Far off, a call doesn't say when the key stops (D206).
        (await organiser.PutAsJsonAsync(self, With(today.AddDays(ApiKeyMiddleware.SunsetWithinDays + 1)), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CallAsync("listings", key)).Headers.Contains(ApiKeyMiddleware.SunsetHeader).ShouldBeFalse();

        // Its last day is today: it works, each call says when it stops, and the page says so.
        (await organiser.PutAsJsonAsync(self, With(today), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        HttpResponseMessage lastCall = await CallAsync("listings", key);
        lastCall.StatusCode.ShouldBe(HttpStatusCode.OK);
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(await api.ScalarAsync<string>(
            "select t.timezone from platform.api_client c join platform.tenant t on t.id = c.tenant_id where c.id = @id", ("id", id)));
        lastCall.Headers.GetValues(ApiKeyMiddleware.SunsetHeader).Single()
            .ShouldBe(ApiClients.StopsAt(today, zone).ToString("r", System.Globalization.CultureInfo.InvariantCulture));
        (await RowAsync(organiser, id)).GetProperty("client").GetProperty("expiresOn").GetString().ShouldBe(today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        (await api.ScalarAsync<long>(
            "select count(*) from platform.audit_event where action = 'platform.api_client.changed' and @id = any(subject_ids) and detail->>'expires_on' = @d",
            ("id", id), ("d", today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)))).ShouldBe(1);

        // A day on, it's refused, saying why only to whoever holds the whole key.
        await api.ExecuteAsync("update platform.api_client set expires_on = @d where id = @id", ("d", today.AddDays(-1)), ("id", id));
        Guid tenant = await api.ScalarAsync<Guid>("select tenant_id from platform.api_client where id = @id", ("id", id));
        ApiKeyMiddleware.Forget(api.Factory.Services.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), tenant, clientId);
        HttpResponseMessage refused = await CallAsync("listings", key);
        JsonElement problem = await JsonAsync(refused, HttpStatusCode.Unauthorized);
        problem.GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:api_client.expired");
        problem.GetProperty("date").GetString()!.ShouldBe(today.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        await ProblemAsync(await CallAsync("listings", clientId + ".somebody-elses-secret"), HttpStatusCode.Unauthorized, "api_client.invalid");
        (await CallAsync("listings", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Its other details can change with the day left as it is; another day gone, or one too far, is refused.
        (await organiser.PutAsJsonAsync(self, With(today.AddDays(-1)), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ProblemAsync(await organiser.PutAsJsonAsync(self, With(today.AddDays(-2)), Ct), HttpStatusCode.BadRequest, "api_client.expires");
        await ProblemAsync(await organiser.PutAsJsonAsync(self, With(today.AddDays(ApiClients.MaxDaysAhead + 1)), Ct), HttpStatusCode.BadRequest, "api_client.expires");
        await ProblemAsync(await organiser.PostAsJsonAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative),
            new { name = "Old", scopes = new[] { "listings.read" }, ratePerMinute = 60, expiresOn = today.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, Ct),
            HttpStatusCode.BadRequest, "api_client.expires");

        // A later day, or none, and it works again with the same key.
        (await organiser.PutAsJsonAsync(self, With(today.AddDays(30)), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CallAsync("listings", key)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await organiser.PutAsJsonAsync(self, With(null), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await api.ScalarAsync<bool>("select expires_on is null from platform.api_client where id = @id", ("id", id))).ShouldBeTrue();
    }

    [Fact]
    public async Task Only_the_county_manages_keys_and_none_reaches_a_young_person()
    {
        RequireDatabase();
        string family = await api.NewAdultAsync();
        HttpClient someone = await SignedInAsync(family);
        await ProblemAsync(await someone.GetAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "api_client.forbidden");
        await ProblemAsync(await someone.PostAsJsonAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative),
            new { name = "Mine", scopes = new[] { "listings.read" }, ratePerMinute = 60 }, Ct), HttpStatusCode.Forbidden, "api_client.forbidden");

        HttpClient organiser = await SignedInAsync(Organiser);
        await ProblemAsync(await organiser.PostAsJsonAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative),
            new { name = "Records", scopes = new[] { "youth.read" }, ratePerMinute = 60 }, Ct), HttpStatusCode.BadRequest, "api_client.scopes");
        await ProblemAsync(await organiser.PostAsJsonAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative),
            new { name = "Fast", scopes = new[] { "listings.read" }, ratePerMinute = 60_000 }, Ct), HttpStatusCode.BadRequest, "api_client.rate");
        await ProblemAsync(await organiser.PostAsJsonAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative),
            new { name = "Site", scopes = new[] { "listings.read" }, ratePerMinute = 60, allowedOrigins = new[] { "http://insecure.example.org" } }, Ct),
            HttpStatusCode.BadRequest, "api_client.origins");

        PostgresException refused = await Should.ThrowAsync<PostgresException>(() => api.ExecuteAsync(
            """
            insert into platform.api_client (id, tenant_id, name, client_id, secret_hash, scopes)
            select gen_random_uuid(), id, 'Records', 'btffffffffffffffff', '\x00', array['listings.read', 'youth.read'] from platform.tenant limit 1
            """));
        refused.ConstraintName.ShouldBe("ck_api_client_scopes");
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrightTime.Api.Auth;
using BrightTime.Hosting.Auth;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Seed;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Api.Tests;

/// <summary>
/// Connecting a provider from the app (D162): the web hands the app a code for the identity, and
/// the signed-in app redeems it here with its verifier. A school's provider only while the county
/// has school sign-in on; a connection to one it has switched off can still be removed.
/// </summary>
/// <remarks>Admins 38 and 39, used by no other API test.</remarks>
[Collection(ApiDatabase.Name)]
public sealed class SchoolConnectApiTests(ApiFixture api)
{
    private const string School = ApiFixture.SchoolKey;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private string Admin(int index) => $"admin@{api.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).ElementAt(index).Slug}.example.org";

    private TenantId Tenant => new(api.Data.TenantId);

    private ExternalLinkCodes Codes => api.Factory.Services.GetRequiredService<ExternalLinkCodes>();

    private static ExternalIdentity Identity(string subject) =>
        new(ApiFixture.SchoolIssuer, subject, ApiFixture.SchoolName, School);

    [Fact]
    public async Task A_school_account_is_connected_by_the_signed_in_app_holding_the_verifier()
    {
        RequireDatabase();
        string email = Admin(38);
        Guid user = SeedIds.For("user/" + email);
        string subject = "school-" + Guid.NewGuid().ToString("N");
        try
        {
            await SetSchoolAsync(true);
            using HttpClient anyone = api.Client();
            (await anyone.GetFromJsonAsync<JsonElement>("api/v1/auth/external/providers", Ct)).EnumerateArray()
                .Select(p => p.GetProperty("key").GetString()).ShouldContain(School);

            using HttpClient app = await SignedInAsync(email);
            (string verifier, string challenge) = Pkce();

            // Another app's verifier: refused, and the code is spent.
            string code = await Codes.IssueAsync(Tenant, Identity(subject), challenge, Ct);
            await ProblemAsync(await app.PostAsJsonAsync("api/v1/auth/external/connect", new { code, verifier = Pkce().Verifier }, Ct),
                HttpStatusCode.BadRequest, "external.code_rejected");
            await ProblemAsync(await app.PostAsJsonAsync("api/v1/auth/external/connect", new { code, verifier }, Ct),
                HttpStatusCode.BadRequest, "external.code_rejected");

            string fresh = await Codes.IssueAsync(Tenant, Identity(subject), challenge, Ct);
            using HttpClient nobody = api.Client();
            (await nobody.PostAsJsonAsync("api/v1/auth/external/connect", new { code = fresh, verifier }, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await app.PostAsJsonAsync("api/v1/auth/external/connect", new { code = fresh, verifier }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await api.ScalarAsync<Guid>(
                "select user_id from identity.app_user_login where login_provider = @i and provider_key = @s",
                ("i", ApiFixture.SchoolIssuer), ("s", subject))).ShouldBe(user);

            JsonElement mine = (await app.GetFromJsonAsync<JsonElement>("api/v1/me/external-logins", Ct)).EnumerateArray()
                .Single(p => p.GetProperty("key").GetString() == School);
            mine.GetProperty("offered").GetBoolean().ShouldBeTrue();
            mine.GetProperty("connectedAt").ValueKind.ShouldBe(JsonValueKind.String);

            // A second school account for the same person: one per provider.
            string another = await Codes.IssueAsync(Tenant, Identity("school-" + Guid.NewGuid().ToString("N")), challenge, Ct);
            await ProblemAsync(await app.PostAsJsonAsync("api/v1/auth/external/connect", new { code = another, verifier }, Ct),
                HttpStatusCode.Conflict, "external.already_connected");

            (await api.ScalarAsync<long>(
                "select count(*) from platform.audit_event where action = 'auth.external.connected' and actor_id = @u and outcome = 'allow'", ("u", user)))
                .ShouldBe(1);
        }
        finally
        {
            await SetSchoolAsync(false);
        }
    }

    [Fact]
    public async Task While_school_sign_in_is_off_nothing_connects_but_a_connection_can_still_be_removed()
    {
        RequireDatabase();
        string email = Admin(39);
        Guid user = SeedIds.For("user/" + email);
        string subject = "school-" + Guid.NewGuid().ToString("N");
        await SetSchoolAsync(false);
        using HttpClient app = await SignedInAsync(email);
        (string verifier, string challenge) = Pkce();

        using HttpClient anyone = api.Client();
        (await anyone.GetFromJsonAsync<JsonElement>("api/v1/auth/external/providers", Ct)).EnumerateArray()
            .Select(p => p.GetProperty("key").GetString()).ShouldNotContain(School);

        string code = await Codes.IssueAsync(Tenant, Identity(subject), challenge, Ct);
        await ProblemAsync(await app.PostAsJsonAsync("api/v1/auth/external/connect", new { code, verifier }, Ct),
            HttpStatusCode.Conflict, "external.unavailable");
        (await api.ScalarAsync<long>("select count(*) from identity.app_user_login where provider_key = @s", ("s", subject))).ShouldBe(0);
        (await app.GetFromJsonAsync<JsonElement>("api/v1/me/external-logins", Ct)).EnumerateArray()
            .Select(p => p.GetProperty("key").GetString()).ShouldNotContain(School);

        // Connected while it was on (as the web would), then switched off: listed, not offered, removable.
        await api.ExecuteAsync(
            """
            insert into identity.app_user_login (login_provider, provider_key, provider_display_name, user_id)
            values (@i, @s, @n, @u)
            """, ("i", ApiFixture.SchoolIssuer), ("s", subject), ("n", ApiFixture.SchoolName), ("u", user));
        JsonElement listed = (await app.GetFromJsonAsync<JsonElement>("api/v1/me/external-logins", Ct)).EnumerateArray()
            .Single(p => p.GetProperty("key").GetString() == School);
        listed.GetProperty("offered").GetBoolean().ShouldBeFalse();

        // Removing needs a recent sign-in, as connecting does.
        using HttpClient stale = ApiFixture.WithBearer(api.Client(), await TokenAsync(user, DateTimeOffset.UtcNow.AddHours(-1)));
        (await stale.DeleteAsync(new Uri($"api/v1/me/external-logins/{School}", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await stale.PostAsJsonAsync("api/v1/auth/external/connect", new { code, verifier }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await app.DeleteAsync(new Uri($"api/v1/me/external-logins/{School}", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await api.ScalarAsync<long>("select count(*) from identity.app_user_login where provider_key = @s", ("s", subject))).ShouldBe(0);
        (await app.DeleteAsync(new Uri($"api/v1/me/external-logins/{School}", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---- helpers ----------------------------------------------------------------------

    private Task SetSchoolAsync(bool on) => api.ExecuteAsync(
        """
        insert into platform.feature_flag (tenant_id, key, is_enabled)
        values (@t, 'integrations.school_sign_in', @on)
        on conflict (tenant_id, key) do update set is_enabled = excluded.is_enabled
        """, ("t", api.Data.TenantId), ("on", on));

    private async Task<HttpClient> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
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

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

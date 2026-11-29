using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Learning.Badges;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Api.Tests;

/// <summary>
/// County training badges from the API (D135): an adult's completion awarded the county's badge
/// shows on <c>GET /me/training/badges</c>, and the county issuer's OB 2.0 profile, revocation list
/// and DID document answer at the tenant's id, where its badges point.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class CourseBadgeApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private async Task<HttpClient> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    [Fact]
    public async Task An_adults_county_badge_is_theirs_to_see_and_the_county_issuer_answers()
    {
        RequireDatabase();
        var org = api.Data.Organisations.Where(o => o.Status == "approved" && api.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org"))
            .OrderBy(o => o.Slug, StringComparer.Ordinal).First();
        string email = $"staff@{org.Slug}.example.org";
        Guid staff = api.Data.Users.Single(u => u.Email == email).Id;
        Guid course = Guid.NewGuid();
        Guid enrolment = Guid.NewGuid();
        string title = "Food hygiene " + ApiFixture.Letters();
        await api.ExecuteAsync(
            """
            insert into workforce.course (id, tenant_id, slug, title, delivery, validity_months, status, published_at)
            values (@c, @t, @s, @title, 'self_paced', 12, 'published', now());
            insert into workforce.course_enrollment (id, tenant_id, course_id, user_id, started_at, completed_at, expires_on)
            values (@e, @t, @c, @u, now(), now(), current_date + 300);
            """,
            ("c", course), ("t", api.Data.TenantId), ("s", "food-hygiene-" + ApiFixture.Letters()), ("title", title), ("e", enrolment), ("u", staff));

        Uri site = new("https://kettle.example.org/");
        await using (AsyncServiceScope scope = api.Factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(api.Data.TenantId), TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), Locale.English);
            Badges badges = scope.ServiceProvider.GetRequiredService<Badges>();
            Guid badge = (await badges.CreateForCourseAsync(site, "Kettle County", title, null, ["Washing hands", "Storing food"], Ct)).Value.Id;
            (await badges.PublishCountyAsync(badge, Ct)).IsSuccess.ShouldBeTrue();
            (await badges.AwardForCourseAsync(new CourseBadgeDue(staff, course, enrolment, badge, title, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(300)), site, Ct))
                .ShouldNotBeNull();
        }

        using HttpClient mine = await SignedInAsync(email);
        JsonElement held = (await JsonAsync(await mine.GetAsync(Relative("api/v1/me/training/badges"), Ct))).EnumerateArray()
            .Single(b => b.GetProperty("courseEnrollmentId").GetGuid() == enrolment);
        held.GetProperty("name").GetString().ShouldBe(title);
        held.GetProperty("status").GetString().ShouldBe("valid");
        held.GetProperty("jwt").GetString()!.Split('.').Length.ShouldBe(3);

        // The county issuer, named by the tenant's id, as its badges point at it.
        using HttpClient anyone = api.Client();
        string issuer = $"api/v1/public/issuers/{api.Data.TenantId:N}";
        (await JsonAsync(await anyone.GetAsync(Relative(issuer + "/ob2"), Ct))).GetProperty("name").GetString().ShouldNotBeNullOrWhiteSpace();
        (await JsonAsync(await anyone.GetAsync(Relative(issuer + "/revocations"), Ct))).GetProperty("revokedCredentials").ValueKind.ShouldBe(JsonValueKind.Array);
        (await JsonAsync(await anyone.GetAsync(Relative(issuer + "/did.json"), Ct))).GetProperty("verificationMethod").GetArrayLength().ShouldBeGreaterThan(0);
        string credential = held.GetProperty("credential").GetString()!;
        (await anyone.GetAsync(Relative(new Uri(credential).PathAndQuery.TrimStart('/')), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}

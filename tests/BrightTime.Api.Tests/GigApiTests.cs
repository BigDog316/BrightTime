using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// The gig board from the API (D131): an organisation's admin posts a gig and opens it; a mentor
/// sees it on the board with its match and applies; the organisation's staff read the
/// applications with the explanation and offer it; the mentor declines; a mentor doesn't post for
/// an organisation, and staff don't apply.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class GigApiTests(ApiFixture api)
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

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        (await JsonAsync(response, status)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);

    [Fact]
    public async Task An_organisation_posts_a_gig_a_mentor_applies_and_declines_the_offer()
    {
        RequireDatabase();
        var org = api.Data.Organisations.Where(o => o.Status == "approved" && api.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org")
                && api.Data.Users.Any(u => u.Email == $"admin@{o.Slug}.example.org"))
            .OrderBy(o => o.Slug, StringComparer.Ordinal).First();
        string email = $"gig-api-{ApiFixture.Letters()}@example.org";
        Guid mentor = Guid.NewGuid();
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'mentor';
            insert into directory.org_membership (id, tenant_id, org_id, user_id, org_role, status, joined_at)
            values (gen_random_uuid(), @t, @o, @u, 'mentor', 'active', now());
            insert into workforce.mentor_profile (user_id, tenant_id, display_name, willing_virtual, status, is_searchable)
            values (@u, @t, 'Robin', true, 'active', true);
            """,
            ("u", mentor), ("t", api.Data.TenantId), ("e", email), ("o", org.Id));
        using HttpClient admin = await SignedInAsync($"admin@{org.Slug}.example.org");
        using HttpClient staff = await SignedInAsync($"staff@{org.Slug}.example.org");
        using HttpClient mine = await SignedInAsync(email);

        string title = "Online maths tutor " + ApiFixture.Letters();
        var gig = new
        {
            title,
            description = "An hour a week of maths help, online.",
            compensationKind = "stipend",
            amountCents = 20000,
            payUnit = "month",
            hoursPerWeek = 1.0m,
            openings = 2,
            isVirtual = true,
        };
        await ProblemAsync(await mine.PostAsJsonAsync($"api/v1/org/{org.Id}/gigs", gig, Ct), HttpStatusCode.Forbidden, "gigs.forbidden");
        await ProblemAsync(await admin.PostAsJsonAsync($"api/v1/org/{org.Id}/gigs", new { title, description = "Unpaid by mistake.", compensationKind = "hourly", openings = 1 }, Ct),
            HttpStatusCode.BadRequest, "gigs.amount");
        Guid id = (await JsonAsync(await admin.PostAsJsonAsync($"api/v1/org/{org.Id}/gigs", gig, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        (await admin.PostAsJsonAsync($"api/v1/org/{org.Id}/gigs/{id}/status", new { status = "open" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        JsonElement board = await JsonAsync(await mine.GetAsync(Relative("api/v1/gigs?virtual=true"), Ct));
        JsonElement entry = board.EnumerateArray().Single(g => g.GetProperty("gig").GetProperty("id").GetGuid() == id);
        entry.GetProperty("match").GetProperty("explanation").GetProperty("place").GetString().ShouldBe("online");
        await ProblemAsync(await staff.GetAsync(Relative("api/v1/gigs"), Ct), HttpStatusCode.Forbidden, "gigs.not_mentor");
        Guid application = (await JsonAsync(await mine.PostAsJsonAsync($"api/v1/gigs/{id}/apply", new { coverNote = "Maths teacher, retired." }, Ct), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();

        JsonElement applications = await JsonAsync(await staff.GetAsync(Relative($"api/v1/org/{org.Id}/gigs/{id}/applications"), Ct));
        JsonElement only = applications.EnumerateArray().Single();
        (only.GetProperty("mentorName").GetString(), only.GetProperty("coverNote").GetString()).ShouldBe(("Robin", "Maths teacher, retired."));
        only.GetProperty("match").GetProperty("explanation").GetProperty("cleared").GetBoolean().ShouldBeFalse();
        (await staff.PostAsJsonAsync($"api/v1/org/{org.Id}/gig-applications/{application}/decide", new { decision = "offer", note = "Welcome" }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);

        JsonElement mineNow = await JsonAsync(await mine.GetAsync(Relative("api/v1/me/gig-applications"), Ct));
        mineNow.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == application).GetProperty("state").GetString().ShouldBe("offered");
        (await mine.PostAsync(Relative($"api/v1/me/gig-applications/{application}/decline"), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ProblemAsync(await mine.PostAsync(Relative($"api/v1/me/gig-applications/{application}/accept"), null, Ct), HttpStatusCode.Conflict, "gigs.answer");
        (await JsonAsync(await admin.GetAsync(Relative($"api/v1/org/{org.Id}/gigs/{id}"), Ct))).GetProperty("filled").GetInt32().ShouldBe(0);
    }
}

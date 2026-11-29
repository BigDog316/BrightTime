using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// Assignments from the API (D132): the organisation's staff can't start an accepted offer while
/// the mentor isn't cleared for the organisation; cleared for the whole county, it starts; the
/// mentor sees it active; staff end it completed; a mentor doesn't start one, and an ended one
/// doesn't end again.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class GigAssignmentApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("America/New_York")).DateTime);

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
    public async Task Staff_start_an_assignment_once_the_mentor_is_cleared_and_end_it()
    {
        RequireDatabase();
        var org = api.Data.Organisations.Where(o => o.Status == "approved" && api.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org"))
            .OrderByDescending(o => o.Slug, StringComparer.Ordinal).First();
        string email = $"assign-api-{ApiFixture.Letters()}@example.org";
        Guid mentor = Guid.NewGuid();
        Guid gig = Guid.NewGuid();
        Guid application = Guid.NewGuid();
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'mentor';
            insert into directory.org_membership (id, tenant_id, org_id, user_id, org_role, status, joined_at)
            values (gen_random_uuid(), @t, @o, @u, 'mentor', 'active', now());
            insert into workforce.mentor_profile (user_id, tenant_id, display_name, status, is_searchable)
            values (@u, @t, 'Robin', 'active', true);
            insert into workforce.gig (id, tenant_id, org_id, title, description, compensation_kind, openings, filled_count, status, is_virtual)
            values (@g, @t, @o, 'Homework club helper', 'Help with homework.', 'volunteer', 2, 1, 'open', true);
            insert into workforce.gig_application (id, tenant_id, gig_id, mentor_user_id, state, applied_at, decided_at)
            values (@a, @t, @g, @u, 'accepted', now(), now());
            """,
            ("u", mentor), ("t", api.Data.TenantId), ("e", email), ("o", org.Id), ("g", gig), ("a", application));
        using HttpClient staff = await SignedInAsync($"staff@{org.Slug}.example.org");
        using HttpClient mine = await SignedInAsync(email);
        string startPath = $"api/v1/org/{org.Id}/gig-applications/{application}/start";

        await ProblemAsync(await mine.PostAsJsonAsync(startPath, new { startsOn = Today }, Ct), HttpStatusCode.Forbidden, "gigs.forbidden");
        await ProblemAsync(await staff.PostAsJsonAsync(startPath, new { startsOn = Today }, Ct), HttpStatusCode.PreconditionFailed, "gigs.not_cleared");
        JsonElement waiting = await JsonAsync(await staff.GetAsync(Relative($"api/v1/org/{org.Id}/gigs/{gig}/assignments"), Ct));
        waiting.GetProperty("waiting").EnumerateArray().Single().GetProperty("gate").GetProperty("cleared").GetBoolean().ShouldBeFalse();

        await api.ExecuteAsync(
            """
            insert into directory.staff_clearance (id, tenant_id, user_id, org_id, clearance_kind, status, completed_on, expires_on)
            values (gen_random_uuid(), @t, @u, null, 'background_check', 'cleared', current_date - 10, current_date + 300),
                   (gen_random_uuid(), @t, @u, null, 'mandated_reporter_training', 'cleared', current_date - 10, current_date + 300);
            """, ("t", api.Data.TenantId), ("u", mentor));
        await ProblemAsync(await staff.PostAsJsonAsync(startPath, new { startsOn = Today.AddYears(2) }, Ct), HttpStatusCode.BadRequest, "gigs.start_date");
        Guid assignment = (await JsonAsync(await staff.PostAsJsonAsync(startPath, new { startsOn = Today }, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ProblemAsync(await staff.PostAsJsonAsync(startPath, new { startsOn = Today }, Ct), HttpStatusCode.Conflict, "gigs.already_started");

        JsonElement assignments = await JsonAsync(await mine.GetAsync(Relative("api/v1/me/assignments"), Ct));
        JsonElement only = assignments.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == assignment);
        (only.GetProperty("status").GetString(), only.GetProperty("gigTitle").GetString()).ShouldBe(("active", "Homework club helper"));
        only.GetProperty("clearanceVerifiedAt").ValueKind.ShouldBe(JsonValueKind.String);

        string endPath = $"api/v1/org/{org.Id}/gig-assignments/{assignment}/end";
        (await staff.PostAsJsonAsync(endPath, new { outcome = "completed", endedOn = Today, note = "Thank you." }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ProblemAsync(await staff.PostAsJsonAsync(endPath, new { outcome = "completed", endedOn = Today }, Ct), HttpStatusCode.Conflict, "gigs.ended");
        await ProblemAsync(await staff.PostAsync(Relative($"api/v1/org/{org.Id}/gig-assignments/{assignment}/resume"), null, Ct), HttpStatusCode.Conflict, "gigs.not_suspended");
        (await api.ScalarAsync<string>("select status || '/' || filled_count from workforce.gig where id = @g", ("g", gig))).ShouldBe("open/1", "a completed assignment keeps its opening");
    }
}

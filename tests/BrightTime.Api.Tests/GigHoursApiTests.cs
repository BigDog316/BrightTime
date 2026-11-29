using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// Hours from the API (D133): a mentor logs hours on their assignment and sees them waiting;
/// staff can't log them, and a mentor can't approve; staff see them waiting for the organisation,
/// reject with no reason refused, then approve; the mentor's assignments carry the total, and the
/// approved entry can't be changed or withdrawn.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class GigHoursApiTests(ApiFixture api)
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
    public async Task A_mentor_logs_hours_and_staff_approve_them()
    {
        RequireDatabase();
        var org = api.Data.Organisations.Where(o => o.Status == "approved" && api.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org"))
            .OrderBy(o => o.Slug, StringComparer.Ordinal).First();
        string email = $"hours-api-{ApiFixture.Letters()}@example.org";
        Guid mentor = Guid.NewGuid();
        Guid gig = Guid.NewGuid();
        Guid assignment = Guid.NewGuid();
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'mentor';
            insert into workforce.mentor_profile (user_id, tenant_id, display_name, status, is_searchable)
            values (@u, @t, 'Robin', 'active', true);
            insert into workforce.gig (id, tenant_id, org_id, title, description, compensation_kind, openings, filled_count, status, is_virtual)
            values (@g, @t, @o, 'Homework club helper', 'Help with homework.', 'volunteer', 1, 1, 'filled', true);
            insert into workforce.gig_assignment (id, tenant_id, gig_id, mentor_user_id, org_id, started_on, status, clearance_verified_at, training_verified_at)
            values (@a, @t, @g, @u, @o, @s, 'active', now(), now());
            """,
            ("u", mentor), ("t", api.Data.TenantId), ("e", email), ("o", org.Id), ("g", gig), ("a", assignment), ("s", Today.AddDays(-3)));
        using HttpClient staff = await SignedInAsync($"staff@{org.Slug}.example.org");
        using HttpClient mine = await SignedInAsync(email);
        string logPath = $"api/v1/me/assignments/{assignment}/hours";

        await ProblemAsync(await staff.PostAsJsonAsync(logPath, new { workedOn = Today, minutes = 90 }, Ct), HttpStatusCode.Forbidden, "hours.not_mentor");
        await ProblemAsync(await mine.PostAsJsonAsync(logPath, new { workedOn = Today.AddDays(1), minutes = 90 }, Ct), HttpStatusCode.BadRequest, "hours.day");
        await ProblemAsync(await mine.PostAsJsonAsync(logPath, new { workedOn = Today, minutes = 0 }, Ct), HttpStatusCode.BadRequest, "hours.minutes");
        Guid entry = (await JsonAsync(await mine.PostAsJsonAsync(logPath, new { workedOn = Today, minutes = 90, activity = "Maths" }, Ct), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        JsonElement logged = await JsonAsync(await mine.GetAsync(Relative(logPath), Ct));
        logged.GetProperty("entries").EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("pending");
        logged.GetProperty("logUntil").GetString().ShouldBe(Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

        await ProblemAsync(await mine.PostAsync(Relative($"api/v1/org/{org.Id}/hours/{entry}/approve"), null, Ct), HttpStatusCode.Forbidden, "hours.forbidden");
        JsonElement waiting = await JsonAsync(await staff.GetAsync(Relative($"api/v1/org/{org.Id}/hours"), Ct));
        waiting.EnumerateArray().Single(w => w.GetProperty("assignment").GetProperty("id").GetGuid() == assignment)
            .GetProperty("pending").GetArrayLength().ShouldBe(1);
        await ProblemAsync(await staff.PostAsJsonAsync($"api/v1/org/{org.Id}/hours/{entry}/reject", new { reason = " " }, Ct), HttpStatusCode.BadRequest, "hours.reason");
        (await staff.PostAsync(Relative($"api/v1/org/{org.Id}/hours/{entry}/approve"), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ProblemAsync(await staff.PostAsync(Relative($"api/v1/org/{org.Id}/hours/{entry}/approve"), null, Ct), HttpStatusCode.Conflict, "hours.decided");

        JsonElement assignments = await JsonAsync(await mine.GetAsync(Relative("api/v1/me/assignments"), Ct));
        assignments.EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == assignment).GetProperty("approvedMinutes").GetInt32().ShouldBe(90);
        await ProblemAsync(await mine.PutAsJsonAsync($"api/v1/me/hours/{entry}", new { workedOn = Today, minutes = 60 }, Ct), HttpStatusCode.Conflict, "hours.approved");
        await ProblemAsync(await mine.DeleteAsync(Relative($"api/v1/me/hours/{entry}"), Ct), HttpStatusCode.Conflict, "hours.approved");
    }
}

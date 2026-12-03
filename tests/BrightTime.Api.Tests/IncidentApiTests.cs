using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// The register of security incidents over the API (D165). Only those holding <c>incident.manage</c>
/// reach it; an incident is opened with the districts whose students' data is involved, each needing
/// a privacy contact; a notice is drafted by one organiser and can't be approved by them, only by
/// another. A family sees the notices they were sent at <c>/me/security-notices</c>.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class IncidentApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";
    private const string SecondOrganiser = "organiser2@kettle.example.org";
    private static readonly Uri Incidents = new("api/v1/organiser/incidents", UriKind.Relative);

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

    private static async Task NoContentAsync(HttpResponseMessage response) =>
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync(Ct));

    [Fact]
    public async Task One_organiser_drafts_a_notice_and_another_approves_it()
    {
        RequireDatabase();
        string family = await api.NewAdultAsync();
        HttpClient someone = await SignedInAsync(family);
        await ProblemAsync(await someone.GetAsync(Incidents, Ct), HttpStatusCode.Forbidden, "incident.forbidden");

        HttpClient organiser = await SignedInAsync(Organiser);
        HttpClient second = await SignedInAsync(SecondOrganiser);
        Guid withContact = Guid.NewGuid();
        Guid noContact = Guid.NewGuid();
        await api.ExecuteAsync(
            """
            insert into integration.district_connection (id, tenant_id, provider, display_name, privacy_contact_name, privacy_contact_email, created_by, updated_by)
            select @c, u.tenant_id, 'oneroster', 'Incident test rosters', 'Pat Reyes', 'privacy@kcsd.example.org', u.id, u.id
              from identity.app_user u where u.normalized_email = upper(@e);
            insert into integration.district_connection (id, tenant_id, provider, display_name, created_by, updated_by)
            select @n, u.tenant_id, 'edfi', 'Incident test, no contact', u.id, u.id
              from identity.app_user u where u.normalized_email = upper(@e);
            """, ("c", withContact), ("n", noContact), ("e", Organiser));
        Guid? incidentId = null;

        try
        {
            object incident = new
            {
                title = "Roster export left readable",
                summary = "A roster export was readable at a guessable address for two days before it was found and removed.",
                dataElements = new[] { "names", "school" },
                discoveredAt = DateTimeOffset.UtcNow.AddHours(-3),
            };
            await ProblemAsync(await organiser.PostAsJsonAsync(Incidents, new { incident, connectionIds = new[] { noContact } }, Ct),
                HttpStatusCode.BadRequest, "incident.no_contact");

            JsonElement opened = await JsonAsync(
                await organiser.PostAsJsonAsync(Incidents, new { incident, connectionIds = new[] { withContact } }, Ct), HttpStatusCode.Created);
            incidentId = opened.GetProperty("id").GetGuid();
            opened.GetProperty("notifyWithinDays").GetInt32().ShouldBe(7);
            JsonElement district = opened.GetProperty("districts").EnumerateArray().ShouldHaveSingleItem();
            district.GetProperty("connectionId").GetGuid().ShouldBe(withContact);
            district.GetProperty("contactEmail").GetString().ShouldBe("privacy@kcsd.example.org");

            Uri notices = new($"api/v1/organiser/incidents/{incidentId}/notices", UriKind.Relative);
            await ProblemAsync(await organiser.PostAsJsonAsync(notices, new { audience = "districts", body = "Too short." }, Ct),
                HttpStatusCode.BadRequest, "incident.body");
            JsonElement drafted = await JsonAsync(await organiser.PostAsJsonAsync(notices, new
            {
                audience = "districts",
                body = "We found a roster export readable at a guessable address. It held names and schools. It has been removed. Call the county's privacy office.",
            }, Ct), HttpStatusCode.Created);
            Guid noticeId = drafted.GetProperty("notices").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetGuid();
            Uri approve = new($"api/v1/organiser/incidents/{incidentId}/notices/{noticeId}/approve", UriKind.Relative);

            await ProblemAsync(await organiser.PostAsync(approve, null, Ct), HttpStatusCode.Forbidden, "incident.own_draft");
            await ProblemAsync(await second.PostAsync(new Uri($"api/v1/organiser/incidents/{Guid.NewGuid()}/notices/{noticeId}/approve", UriKind.Relative), null, Ct),
                HttpStatusCode.NotFound, "incident.notice_not_found");
            await NoContentAsync(await second.PostAsync(approve, null, Ct));
            (await api.ScalarAsync<long>(
                "select count(*) from platform.job where job_type = 'integration.incident_district_mail' and payload->>'noticeId' = @n",
                ("n", noticeId.ToString()))).ShouldBe(1);

            JsonElement found = await JsonAsync(await organiser.GetAsync(new Uri($"api/v1/organiser/incidents/{incidentId}", UriKind.Relative), Ct));
            found.GetProperty("notices").EnumerateArray().ShouldHaveSingleItem().GetProperty("approvedAt").ValueKind.ShouldBe(JsonValueKind.String);
            (await JsonAsync(await organiser.GetAsync(new Uri("api/v1/organiser/incidents?open=true", UriKind.Relative), Ct)))
                .EnumerateArray().ShouldContain(i => i.GetProperty("id").GetGuid() == incidentId);

            await ProblemAsync(await organiser.PostAsJsonAsync(new Uri($"api/v1/organiser/incidents/{incidentId}/close", UriKind.Relative),
                new { note = "Removed and keys rotated." }, Ct), HttpStatusCode.Conflict, "incident.districts_untold");

            // A family's notice reaches them through the worker; here its recipient row is written directly.
            JsonElement familiesDraft = await JsonAsync(await organiser.PostAsJsonAsync(notices, new
            {
                audience = "families",
                familiesScope = "everyone",
                body = "Some of what we hold about families was readable by others for two days. It is now removed. Here is what it held and who to ask.",
            }, Ct), HttpStatusCode.Created);
            Guid familiesNotice = familiesDraft.GetProperty("notices").EnumerateArray()
                .Single(n => n.GetProperty("audience").GetString() == "families").GetProperty("id").GetGuid();
            await NoContentAsync(await second.PostAsync(new Uri($"api/v1/organiser/incidents/{incidentId}/notices/{familiesNotice}/approve", UriKind.Relative), null, Ct));
            (await JsonAsync(await someone.GetAsync(new Uri("api/v1/me/security-notices", UriKind.Relative), Ct))).GetArrayLength().ShouldBe(0);
            await api.ExecuteAsync(
                """
                insert into integration.security_incident_recipient (notice_id, user_id, tenant_id)
                select @n, u.id, u.tenant_id from identity.app_user u where u.normalized_email = upper(@e)
                """, ("n", familiesNotice), ("e", family));
            JsonElement mine = (await JsonAsync(await someone.GetAsync(new Uri("api/v1/me/security-notices", UriKind.Relative), Ct)))
                .EnumerateArray().ShouldHaveSingleItem();
            mine.GetProperty("title").GetString().ShouldBe("Roster export left readable");
            mine.GetProperty("body").GetString()!.ShouldStartWith("Some of what we hold");
        }
        finally
        {
            await api.ExecuteAsync("delete from platform.job where job_type like 'integration.incident%' and (payload->>'incidentId' = @i or payload->>'noticeId' in (select id::text from integration.security_incident_notice where incident_id = @g))",
                ("i", (incidentId ?? Guid.Empty).ToString()), ("g", incidentId ?? Guid.Empty));
            await api.ExecuteAsync("delete from integration.security_incident where id = @i", ("i", incidentId ?? Guid.Empty));
            await api.ExecuteAsync("delete from integration.district_connection where id in (@c, @n)", ("c", withContact), ("n", noContact));
        }
    }
}

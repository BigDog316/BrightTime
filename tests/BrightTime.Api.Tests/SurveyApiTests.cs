using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// Surveys from the API (D140). The county's organiser writes a resident survey (a choice, a
/// scale, barriers and a few words), reorders and trims it, and opens it; its questions are then
/// fixed. Residents answer with no account: answers that don't fit, a missing required answer, an
/// email in the words, an unknown neighbourhood and an age band not on the list are refused. Below
/// the county's threshold the results hide the total and the words; at it, small counts are hidden
/// with a partner, the words are listed in alphabetical order, and barriers are counted by
/// neighbourhood. A youth survey is answered once by a young person of 15, the response holding
/// no account and no audit row naming them; a 12-year-old and an adult can't; nobody answers once
/// it's closed; a young person can't reach the organisers' routes.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class SurveyApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";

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

    private async Task<(string Email, Guid Id)> AccountAsync(string prefix, int? age)
    {
        string email = $"{prefix}-{ApiFixture.Letters()}@example.org";
        Guid id = Guid.NewGuid();
        DateOnly? month = age is { } years ? DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-years).AddMonths(-2) : null;
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind, birth_month)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', @k, @m);
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = @r;
            """,
            ("u", id), ("t", api.Data.TenantId), ("e", email), ("k", age is null ? "adult" : "youth"),
            ("m", month is { } m ? new DateOnly(m.Year, m.Month, 1) : DBNull.Value), ("r", age is null ? "adult" : "youth"));
        return (email, id);
    }

    [Fact]
    public async Task Residents_answer_anonymously_and_organisers_read_suppressed_results()
    {
        RequireDatabase();
        int threshold = await api.ScalarAsync<short>("select analytics.min_cell(@t, 'survey')", ("t", api.Data.TenantId));
        string hoods = await api.ScalarAsync<string>(
            "select string_agg(id::text, ',' order by code) from (select id, code from platform.neighbourhood where tenant_id = @t and kind = 'neighbourhood' order by code limit 2) n",
            ("t", api.Data.TenantId));
        Guid[] hood = [.. hoods.Split(',').Select(Guid.Parse)];

        // The organiser writes the survey.
        using HttpClient organiser = await SignedInAsync(Organiser);
        string title = "Getting around " + ApiFixture.Letters();
        Guid survey = (await JsonAsync(await organiser.PostAsJsonAsync("api/v1/organiser/surveys",
            new { kind = "resident_needs", title, intro = "Five minutes, no names." }, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        string at = $"api/v1/organiser/surveys/{survey}";
        await ProblemAsync(await organiser.PostAsJsonAsync($"{at}/status", new { status = "open" }, Ct), HttpStatusCode.BadRequest, "surveys.no_questions");
        await ProblemAsync(await organiser.PostAsJsonAsync($"{at}/questions", new { kind = "single", text = "How do you travel?", required = true, options = new[] { "Bus" } }, Ct),
            HttpStatusCode.BadRequest, "surveys.options");
        await NoContentAsync(await organiser.PostAsJsonAsync($"{at}/questions", new { kind = "text", text = "Anything else?", required = false }, Ct));
        await NoContentAsync(await organiser.PostAsJsonAsync($"{at}/questions", new { kind = "single", text = "How do you travel?", required = true, options = new[] { "Bus", "Walk", "Car" } }, Ct));
        await NoContentAsync(await organiser.PostAsJsonAsync($"{at}/questions", new { kind = "scale", text = "How easy is it?", required = false }, Ct));
        await NoContentAsync(await organiser.PostAsJsonAsync($"{at}/questions", new { kind = "barriers", text = "What gets in the way?", required = false }, Ct));
        await ProblemAsync(await organiser.PostAsJsonAsync($"{at}/questions", new { kind = "barriers", text = "Again?", required = false }, Ct),
            HttpStatusCode.BadRequest, "surveys.one_barriers");
        await NoContentAsync(await organiser.PostAsJsonAsync($"{at}/questions", new { kind = "multiple", text = "Spare?", required = false, options = new[] { "a", "b" } }, Ct));
        await NoContentAsync(await organiser.DeleteAsync(new Uri($"{at}/questions/q5", UriKind.Relative), Ct));
        // The words to the end: q2 q3 q4 q1.
        for (int i = 0; i < 3; i++)
        {
            await NoContentAsync(await organiser.PostAsJsonAsync($"{at}/questions/q1/move", new { direction = "down" }, Ct));
        }

        JsonElement draft = await JsonAsync(await organiser.GetAsync(new Uri(at, UriKind.Relative), Ct));
        draft.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("key").GetString()).ShouldBe(["q2", "q3", "q4", "q1"]);
        draft.GetProperty("questions")[2].GetProperty("options").GetArrayLength().ShouldBe(12);

        // Not open yet: nobody sees it. Open: its questions are fixed.
        await ProblemAsync(await api.Client().GetAsync(new Uri($"api/v1/public/surveys/{survey}", UriKind.Relative), Ct), HttpStatusCode.NotFound, "surveys.closed");
        await NoContentAsync(await organiser.PostAsJsonAsync($"{at}/status", new { status = "open" }, Ct));
        await ProblemAsync(await organiser.PostAsJsonAsync($"{at}/questions", new { kind = "text", text = "Late?", required = false }, Ct),
            HttpStatusCode.Conflict, "surveys.not_draft");

        // A resident, with no account.
        using HttpClient resident = api.Client();
        JsonElement form = await JsonAsync(await resident.GetAsync(new Uri($"api/v1/public/surveys/{survey}", UriKind.Relative), Ct));
        form.GetProperty("title").GetString().ShouldBe(title);
        string respond = $"api/v1/public/surveys/{survey}/responses";
        await ProblemAsync(await resident.PostAsJsonAsync(respond, new { answers = new Dictionary<string, object> { ["q3"] = new { scale = 4 } } }, Ct),
            HttpStatusCode.BadRequest, "surveys.required");
        await ProblemAsync(await resident.PostAsJsonAsync(respond, new { answers = new Dictionary<string, object> { ["q2"] = new { choice = "o9" } } }, Ct),
            HttpStatusCode.BadRequest, "surveys.answer");
        await ProblemAsync(await resident.PostAsJsonAsync(respond, new { answers = new Dictionary<string, object> { ["q2"] = new { choice = "o1" }, ["q1"] = new { text = "Write to me at sam@example.net" } } }, Ct),
            HttpStatusCode.BadRequest, "screening.personal_information");
        await ProblemAsync(await resident.PostAsJsonAsync(respond, new { neighbourhood = Guid.NewGuid(), answers = new Dictionary<string, object> { ["q2"] = new { choice = "o1" } } }, Ct),
            HttpStatusCode.BadRequest, "surveys.neighbourhood");
        await ProblemAsync(await resident.PostAsJsonAsync(respond, new { ageBand = "9_12", answers = new Dictionary<string, object> { ["q2"] = new { choice = "o1" } } }, Ct),
            HttpStatusCode.BadRequest, "surveys.age_band");

        // One answers; the results hide everything small.
        await NoContentAsync(await resident.PostAsJsonAsync(respond, new
        {
            neighbourhood = hood[0],
            ageBand = "adult",
            answers = new Dictionary<string, object>
            {
                ["q2"] = new { choice = "o3" },
                ["q4"] = new { choices = new[] { "cost", "transportation" } },
                ["q1"] = new { text = "Zebra crossings near the library." },
            },
        }, Ct));
        JsonElement early = await JsonAsync(await organiser.GetAsync(new Uri($"{at}/results", UriKind.Relative), Ct));
        early.GetProperty("responses").ValueKind.ShouldBe(JsonValueKind.Null);
        // Nor does the survey itself, or the list, say how many: a known total would unlock a hidden cell.
        (await JsonAsync(await organiser.GetAsync(new Uri(at, UriKind.Relative), Ct))).GetProperty("responses").ValueKind.ShouldBe(JsonValueKind.Null);
        (await JsonAsync(await organiser.GetAsync(new Uri("api/v1/organiser/surveys", UriKind.Relative), Ct))).EnumerateArray()
            .Single(s => s.GetProperty("id").GetGuid() == survey).GetProperty("responses").ValueKind.ShouldBe(JsonValueKind.Null);
        JsonElement earlyWords = early.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("key").GetString() == "q1");
        (earlyWords.GetProperty("texts").GetArrayLength(), earlyWords.GetProperty("textsHidden").GetBoolean()).ShouldBe((0, true));

        // Enough answer: all by bus but the one by car, half from each neighbourhood.
        for (int i = 1; i < threshold + 2; i++)
        {
            await NoContentAsync(await resident.PostAsJsonAsync(respond, new
            {
                neighbourhood = hood[i % 2],
                answers = new Dictionary<string, object>
                {
                    ["q2"] = new { choice = "o1" },
                    ["q3"] = new { scale = 2 },
                    ["q4"] = new { choices = new[] { "cost" } },
                    ["q1"] = new { text = i == 1 ? "A later bus." : null },
                },
            }, Ct));
        }

        JsonElement results = await JsonAsync(await organiser.GetAsync(new Uri($"{at}/results", UriKind.Relative), Ct));
        results.GetProperty("responses").GetInt64().ShouldBe(threshold + 2);
        JsonElement travel = results.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("key").GetString() == "q2");
        // Car (1) is hidden; walk (0) is published; bus, above the threshold, is hidden too as its partner.
        long?[] counts = [.. travel.GetProperty("counts").EnumerateArray().Select(c => c.GetProperty("count").ValueKind == JsonValueKind.Null ? (long?)null : c.GetProperty("count").GetInt64())];
        counts.ShouldBe([null, 0, null]);
        JsonElement words = results.GetProperty("questions").EnumerateArray().Single(q => q.GetProperty("key").GetString() == "q1");
        words.GetProperty("texts").EnumerateArray().Select(t => t.GetString()).ShouldBe(["A later bus.", "Zebra crossings near the library."]);
        results.GetProperty("byNeighbourhood").GetArrayLength().ShouldBe(2);
        results.GetProperty("suppression").GetProperty("suppressedCells").GetInt32().ShouldBeGreaterThan(0);
        (await api.ScalarAsync<long>("select count(*) from landscape.reported_barrier b join landscape.survey_response r on r.id = b.response_id where r.survey_id = @s", ("s", survey)))
            .ShouldBe(threshold + 3);
        (await api.ScalarAsync<long>("select count(*) from landscape.survey_response where survey_id = @s and (respondent_user_id is not null or respondent_token_hash is not null)", ("s", survey)))
            .ShouldBe(0);

        // Closed: nobody answers.
        await NoContentAsync(await organiser.PostAsJsonAsync($"{at}/status", new { status = "closed" }, Ct));
        await ProblemAsync(await resident.PostAsJsonAsync(respond, new { answers = new Dictionary<string, object> { ["q2"] = new { choice = "o1" } } }, Ct),
            HttpStatusCode.NotFound, "surveys.closed");
    }

    [Fact]
    public async Task A_young_person_answers_a_youth_survey_once_and_it_doesnt_say_who()
    {
        RequireDatabase();
        (string teenEmail, Guid teen) = await AccountAsync("voice", 15);
        (string youngerEmail, _) = await AccountAsync("younger", 12);
        (string adultEmail, _) = await AccountAsync("grown", null);

        using HttpClient organiser = await SignedInAsync(Organiser);
        string title = "Your say " + ApiFixture.Letters();
        Guid survey = (await JsonAsync(await organiser.PostAsJsonAsync("api/v1/organiser/surveys",
            new { kind = "youth_voice", title }, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await NoContentAsync(await organiser.PostAsJsonAsync($"api/v1/organiser/surveys/{survey}/questions",
            new { kind = "single", text = "Is there enough to do after school?", required = true, options = new[] { "Yes", "No" } }, Ct));
        await NoContentAsync(await organiser.PostAsJsonAsync($"api/v1/organiser/surveys/{survey}/status", new { status = "open" }, Ct));

        // Not on the public page: it's for young people, in the app.
        await ProblemAsync(await api.Client().GetAsync(new Uri($"api/v1/public/surveys/{survey}", UriKind.Relative), Ct), HttpStatusCode.NotFound, "surveys.closed");

        using HttpClient young = await SignedInAsync(teenEmail);
        JsonElement mine = (await JsonAsync(await young.GetAsync(new Uri("api/v1/surveys", UriKind.Relative), Ct))).EnumerateArray().Single(s => s.GetProperty("id").GetGuid() == survey);
        mine.GetProperty("answered").GetBoolean().ShouldBeFalse();
        long audited = await api.ScalarAsync<long>("select count(*) from platform.audit_event where actor_id = @u", ("u", teen));

        string respond = $"api/v1/surveys/{survey}/responses";
        await NoContentAsync(await young.PostAsJsonAsync(respond, new { answers = new Dictionary<string, object> { ["q1"] = new { choice = "o2" } } }, Ct));
        await ProblemAsync(await young.PostAsJsonAsync(respond, new { answers = new Dictionary<string, object> { ["q1"] = new { choice = "o1" } } }, Ct),
            HttpStatusCode.Conflict, "surveys.answered");
        (await JsonAsync(await young.GetAsync(new Uri("api/v1/surveys", UriKind.Relative), Ct))).EnumerateArray()
            .Single(s => s.GetProperty("id").GetGuid() == survey).GetProperty("answered").GetBoolean().ShouldBeTrue();

        // The response names nobody: no account, a keyed hash, the band from their account; no audit row names them.
        string row = await api.ScalarAsync<string>(
            "select (respondent_user_id is null)::text || '|' || (respondent_token_hash is not null)::text || '|' || age_band from landscape.survey_response where survey_id = @s",
            ("s", survey));
        row.ShouldBe("true|true|15_17");
        (await api.ScalarAsync<long>("select count(*) from platform.audit_event where actor_id = @u", ("u", teen))).ShouldBe(audited);

        // A 12-year-old and an adult can't; the young person can't reach the organisers' routes.
        using HttpClient younger = await SignedInAsync(youngerEmail);
        (await JsonAsync(await younger.GetAsync(new Uri("api/v1/surveys", UriKind.Relative), Ct))).GetArrayLength().ShouldBe(0);
        await ProblemAsync(await younger.PostAsJsonAsync(respond, new { answers = new Dictionary<string, object> { ["q1"] = new { choice = "o1" } } }, Ct),
            HttpStatusCode.Forbidden, "surveys.not_for_you");
        using HttpClient adult = await SignedInAsync(adultEmail);
        await ProblemAsync(await adult.PostAsJsonAsync(respond, new { answers = new Dictionary<string, object> { ["q1"] = new { choice = "o1" } } }, Ct),
            HttpStatusCode.Forbidden, "surveys.not_for_you");
        await ProblemAsync(await young.GetAsync(new Uri("api/v1/organiser/surveys", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "surveys.forbidden");
        await ProblemAsync(await young.GetAsync(new Uri($"api/v1/organiser/surveys/{survey}/results", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "surveys.forbidden");
    }
}

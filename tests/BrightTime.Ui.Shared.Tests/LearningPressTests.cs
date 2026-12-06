using System.Net;
using System.Text.Json;
using BrightTime.Ui.Shared.Pages;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using L = BrightTime.Ui.Shared.Tests.LearnerRecordScreenTests;
using P = BrightTime.Ui.Shared.Tests.PlaylistScreenTests;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// The learning and portfolio screens, pressed (D199): interests, skills, a goal, a project and
/// its pictures, the portfolio's settings, and a playlist's start and steps. What is chosen and
/// typed is what each save sends, the screen says what came back, and a refusal is said on the
/// screen with what was chosen or typed kept.
/// </summary>
public sealed class LearningPressTests : ScreenPressTests
{
    private const string OwnSkill = "aa000000-0000-0000-0000-000000000002";
    private const string Mussels = "e0000000-0000-0000-0000-000000000001";

    private static FakeApi Youth() => SignedIn("youth")
        .Json(HttpMethod.Get, "me/saved-items", "[]")
        .Json(HttpMethod.Get, "me/learning/terms", L.Terms)
        .Json(HttpMethod.Get, "me/goals", L.GoalList)
        .Json(HttpMethod.Get, "me/skills", L.SkillList)
        .Json(HttpMethod.Get, "me/projects", L.ProjectList)
        .Json(HttpMethod.Get, "me/portfolio", L.Portfolio());

    // ---- interests ---------------------------------------------------------------------------

    private const string InterestTerms = """
        [{"code":"arts","name":"Arts","parentCode":null,"sortOrder":1},{"code":"science","name":"Science","parentCode":null,"sortOrder":2},
         {"code":"sports","name":"Sports","parentCode":null,"sortOrder":3}]
        """;

    [Fact]
    public async Task The_interests_ticked_are_what_the_save_sends()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "public/taxonomy/interest", InterestTerms)
            .Json(HttpMethod.Get, "me/interests", """[{"code":"arts","name":"Arts","weight":3}]""")
            .Json(HttpMethod.Put, "me/interests", "", HttpStatusCode.NoContent);
        await StartAsync(api);
        IRenderedComponent<Interests> screen = Render<Interests>();
        screen.WaitForAssertion(() => screen.FindAll("input[type=checkbox]")[0].HasAttribute("checked").ShouldBeTrue());

        await screen.FindAll("input[type=checkbox]")[0].ChangeAsync(false);
        await screen.FindAll("input[type=checkbox]")[2].ChangeAsync(true);
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe("/"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, "me/interests").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("interests").EnumerateArray()
            .Select(i => (i.GetProperty("code").GetString(), i.GetProperty("weight").GetInt32()))
            .ShouldBe([("sports", 3)]);
    }

    [Fact]
    public async Task A_refused_interests_save_is_said_beside_it_and_keeps_the_ticks()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "public/taxonomy/interest", InterestTerms)
            .Json(HttpMethod.Get, "me/interests", "[]")
            .On(HttpMethod.Put, "me/interests", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "interests.unknown"));
        await StartAsync(api);
        IRenderedComponent<Interests> screen = Render<Interests>();
        screen.WaitForAssertion(() => screen.FindAll("input[type=checkbox]").Count.ShouldBe(3));
        string before = Address;

        await screen.FindAll("input[type=checkbox]")[1].ChangeAsync(true);
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim().ShouldBe("Some of those interests aren't offered here."));
        screen.FindAll("[role=alert] button").ShouldBeEmpty("trying again is the save, not a reload (found here, D199)");
        screen.FindAll("input[type=checkbox]")[1].HasAttribute("checked").ShouldBeTrue();
        Address.ShouldBe(before);
    }

    // ---- skills ------------------------------------------------------------------------------

    [Fact]
    public async Task A_skill_added_its_level_changed_and_removed_each_send_what_was_chosen()
    {
        using FakeApi api = Youth()
            .On(HttpMethod.Post, "me/skills", r =>
            {
                bool maps = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains(L.Maps, StringComparison.Ordinal);
                return FakeApi.Respond(HttpStatusCode.OK, maps
                    ? $$"""{"id":"aa000000-0000-0000-0000-000000000003","termId":"{{L.Maps}}","name":"Map reading","level":1,"endorsed":false,"endorsedBy":null,"assertedAt":"2026-12-06T10:00:00Z"}"""
                    : $$"""{"id":"{{OwnSkill}}","termId":"{{L.Teamwork}}","name":"Teamwork","level":4,"endorsed":false,"endorsedBy":null,"assertedAt":"2026-10-01T12:00:00Z"}""");
            })
            .Json(HttpMethod.Delete, $"me/skills/{OwnSkill}", "", HttpStatusCode.NoContent);
        await StartAsync(api);
        IRenderedComponent<Skills> screen = Render<Skills>();
        screen.WaitForAssertion(() => screen.Find("#new-skill"));
        screen.FindAll($"#new-skill option[value='{L.Teamwork}']").ShouldBeEmpty("listed already");

        // Added, at a level.
        await screen.Find("#new-skill").ChangeAsync(L.Maps);
        await screen.Find("#new-level").ChangeAsync("1");
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Added Map reading."));
        screen.Find("#new-skill").GetAttribute("value").ShouldBeNullOrEmpty();
        using (JsonDocument added = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/skills").ShouldHaveSingleItem().Body))
        {
            (added.RootElement.GetProperty("termId").GetString(), added.RootElement.GetProperty("level").GetInt32()).ShouldBe((L.Maps, 1));
        }

        // Their own skill's level changed.
        string level = "#level-" + OwnSkill.Replace("-", "", StringComparison.Ordinal);
        await screen.Find(level).ChangeAsync("4");
        screen.WaitForAssertion(() => screen.Find(level).GetAttribute("value").ShouldBe("4"));
        Shown(screen).ShouldContain(">Saved.</p>");
        using (JsonDocument changed = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/skills")[1].Body))
        {
            (changed.RootElement.GetProperty("termId").GetString(), changed.RootElement.GetProperty("level").GetInt32()).ShouldBe((L.Teamwork, 4));
        }

        // Removed, once asked.
        AngleSharp.Dom.IElement card = screen.FindAll("li.card").Single(c => c.QuerySelector("h3")!.TextContent == "Teamwork");
        await card.QuerySelector("button")!.ClickAsync(new MouseEventArgs());
        await Button(screen, "Yes, remove it").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Removed Teamwork."));
        api.SentTo(HttpMethod.Delete, $"me/skills/{OwnSkill}").Count.ShouldBe(1);
        screen.FindAll("li.card h3").Select(h => h.TextContent).ShouldNotContain("Teamwork");
    }

    [Fact]
    public async Task A_refused_skill_says_why_beside_the_add_and_keeps_the_choice()
    {
        using FakeApi api = Youth().On(HttpMethod.Post, "me/skills", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "skills.term"));
        await StartAsync(api);
        IRenderedComponent<Skills> screen = Render<Skills>();
        screen.WaitForAssertion(() => screen.Find("#new-skill"));

        await screen.Find("#new-skill").ChangeAsync(L.Maps);
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim().ShouldBe("Choose a skill from this county's list."));
        screen.Find("#new-skill").GetAttribute("value").ShouldBe(L.Maps);
        screen.Find("form button[type=submit]").HasAttribute("disabled").ShouldBeFalse();
    }

    // ---- a goal ------------------------------------------------------------------------------

    [Fact]
    public async Task A_new_goal_sends_what_was_written_and_chosen()
    {
        using FakeApi api = Youth().Json(HttpMethod.Post, "me/goals", GoalAnswer(L.Walk));
        await StartAsync(api);
        IRenderedComponent<GoalForm> screen = Render<GoalForm>();
        screen.WaitForAssertion(() => screen.Find("#goal-title"));

        await screen.Find("#goal-title").ChangeAsync(" Lead a river walk ");
        await screen.Find("#goal-detail").ChangeAsync("For the younger group");
        await screen.Find("#goal-target").ChangeAsync(L.Rivers);
        await screen.Find("#goal-by").ChangeAsync("2027-06-01");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe("/portfolio/goals"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/goals").ShouldHaveSingleItem().Body);
        JsonElement sent = body.RootElement;
        (sent.GetProperty("title").GetString(), sent.GetProperty("detail").GetString()).ShouldBe(("Lead a river walk", "For the younger group"));
        (sent.GetProperty("targetTermId").GetString(), sent.GetProperty("targetDate").GetString()).ShouldBe((L.Rivers, "2027-06-01"));
        sent.GetProperty("status").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_changed_goal_sends_it_whole_and_a_refusal_keeps_what_was_typed()
    {
        bool refuse = true;
        using FakeApi api = Youth().On(HttpMethod.Put, $"me/goals/{L.Walk}", _ => refuse
            ? FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "goals.text")
            : FakeApi.Respond(HttpStatusCode.OK, GoalAnswer(L.Walk)));
        await StartAsync(api);
        IRenderedComponent<GoalForm> screen = Render<GoalForm>(p => p.Add(c => c.Id, Guid.Parse(L.Walk)));
        screen.WaitForAssertion(() => screen.Find("#goal-title").GetAttribute("value").ShouldBe("Lead a river walk"));
        string before = Address;

        await screen.Find("#goal-title").ChangeAsync("Lead two river walks");
        await screen.Find("#goal-by").ChangeAsync("");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim()
            .ShouldBe("Give a title of up to 200 characters, and up to 2,000 more about it."));
        screen.Find("#goal-title").GetAttribute("value").ShouldBe("Lead two river walks");
        Address.ShouldBe(before);

        refuse = false;
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => Address.ShouldBe("/portfolio/goals"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"me/goals/{L.Walk}")[^1].Body);
        JsonElement sent = body.RootElement;
        (sent.GetProperty("title").GetString(), sent.GetProperty("detail").GetString(), sent.GetProperty("targetTermId").GetString())
            .ShouldBe(("Lead two river walks", "For the younger group", L.Rivers), "what wasn't changed goes back as it came");
        sent.GetProperty("targetDate").ValueKind.ShouldBe(JsonValueKind.Null, "the date cleared");
        sent.GetProperty("status").ValueKind.ShouldBe(JsonValueKind.Null, "where it stands is kept");
    }

    private static string GoalAnswer(string id) => $$"""
        {"id":"{{id}}","title":"Lead a river walk","detail":null,"targetTermId":null,"target":null,"targetDate":null,"status":"active",
         "createdAt":"2026-10-01T12:00:00Z","achievedAt":null}
        """;

    // ---- a project ---------------------------------------------------------------------------

    [Fact]
    public async Task A_new_project_sends_what_was_written_and_the_activity_chosen()
    {
        using FakeApi api = Youth().Json(HttpMethod.Post, "me/projects", L.Project(Mussels, "Mussel map", "draft"));
        await StartAsync(api);
        IRenderedComponent<ProjectForm> screen = Render<ProjectForm>();
        screen.WaitForAssertion(() => screen.Find("#project-activity"));
        screen.FindAll("#project-activity option").Count.ShouldBe(2, "none, and the one activity with a listing, once");

        await screen.Find("#project-title").ChangeAsync("Mussel map");
        await screen.Find("#project-text").ChangeAsync("  ");
        await screen.Find("#project-activity").ChangeAsync(L.Rowing);
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe("/portfolio/projects"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/projects").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("title").GetString().ShouldBe("Mussel map");
        body.RootElement.GetProperty("description").ValueKind.ShouldBe(JsonValueKind.Null);
        body.RootElement.GetProperty("listingId").GetString().ShouldBe(L.Rowing);
    }

    [Fact]
    public async Task A_refused_project_says_why_and_keeps_what_was_typed()
    {
        using FakeApi api = Youth().On(HttpMethod.Put, $"me/projects/{Mussels}", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "projects.text"));
        await StartAsync(api);
        IRenderedComponent<ProjectForm> screen = Render<ProjectForm>(p => p.Add(c => c.Id, Guid.Parse(Mussels)));
        screen.WaitForAssertion(() => screen.Find("#project-title").GetAttribute("value").ShouldBe("Mussel map"));
        string before = Address;

        await screen.Find("#project-title").ChangeAsync("Mussel map, with a key");
        await screen.FindAll("form")[0].SubmitAsync();

        screen.WaitForAssertion(() => screen.FindAll("form")[0].QuerySelector("[role=alert]")!.TextContent.Trim()
            .ShouldBe("Give a title of up to 200 characters, and a description of up to 10,000."));
        screen.Find("#project-title").GetAttribute("value").ShouldBe("Mussel map, with a key");
        Address.ShouldBe(before);
    }

    [Fact]
    public async Task A_picture_is_sent_with_what_it_shows_and_a_refusal_keeps_the_words()
    {
        bool refuse = true;
        using FakeApi api = Youth()
            .On(HttpMethod.Post, $"me/projects/{Mussels}/pictures", _ => refuse
                ? FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "projects.picture_alt")
                : FakeApi.Respond(HttpStatusCode.OK, L.Project(Mussels, "Mussel map", "draft")
                    .Replace("\"updatedAt\"", "\"pictures\":[{\"mediaId\":\"ed000000-0000-0000-0000-000000000001\",\"alt\":\"Mussels on a stone\",\"caption\":\"By the bridge\"}],\"updatedAt\"", StringComparison.Ordinal)));
        await StartAsync(api);
        IRenderedComponent<ProjectForm> screen = Render<ProjectForm>(p => p.Add(c => c.Id, Guid.Parse(Mussels)));
        screen.WaitForAssertion(() => screen.Find("#picture-alt"));
        Button(screen, "Add the picture").HasAttribute("disabled").ShouldBeTrue("no file yet");

        // Not a photo: said at once, and nothing to send.
        screen.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("notes", "notes.txt", contentType: "text/plain"));
        screen.WaitForAssertion(() => screen.FindAll("form")[1].QuerySelector("[role=alert]")!.TextContent.Trim()
            .ShouldBe("Choose a PNG or JPEG photo of up to 5 MB, at least 320 pixels on each side."));
        Button(screen, "Add the picture").HasAttribute("disabled").ShouldBeTrue();

        // A photo, said in words: refused, then sent again.
        screen.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary([0x89, 0x50, 0x4E, 0x47], "mussels.png", contentType: "image/png"));
        screen.WaitForAssertion(() => Button(screen, "Add the picture").HasAttribute("disabled").ShouldBeFalse());
        await screen.Find("#picture-alt").ChangeAsync(" Mussels on a stone ");
        await screen.Find("#picture-caption").ChangeAsync("By the bridge");
        await screen.FindAll("form")[1].SubmitAsync();
        screen.WaitForAssertion(() => screen.FindAll("form")[1].QuerySelector("[role=alert]")!.TextContent.Trim()
            .ShouldBe("Say what the picture shows, in up to 250 characters."));
        (screen.Find("#picture-alt").GetAttribute("value"), screen.Find("#picture-caption").GetAttribute("value")).ShouldBe((" Mussels on a stone ", "By the bridge"));

        refuse = false;
        await screen.FindAll("form")[1].SubmitAsync();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Picture added."));
        screen.Find("#picture-alt").GetAttribute("value").ShouldBeNullOrEmpty();
        screen.Find("figure.project-picture").TextContent.ShouldContain("By the bridge");
        string sent = api.SentTo(HttpMethod.Post, $"me/projects/{Mussels}/pictures")[^1].Body;
        sent.ShouldContain("name=alt");
        sent.ShouldContain("Mussels on a stone");
        sent.ShouldNotContain(" Mussels on a stone ", Case.Sensitive, "trimmed");
        sent.ShouldContain("By the bridge");
    }

    // ---- the portfolio's settings ------------------------------------------------------------

    [Fact]
    public async Task The_portfolio_settings_chosen_are_what_the_save_sends()
    {
        using FakeApi api = Youth().Json(HttpMethod.Put, "me/portfolio", L.Portfolio("link_only"));
        await StartAsync(api);
        IRenderedComponent<PortfolioSettings> screen = Render<PortfolioSettings>();
        screen.WaitForAssertion(() => screen.Find("#display-name").GetAttribute("value").ShouldBe("Kofi R"));
        screen.FindAll("#slug").ShouldBeEmpty("a private portfolio has no link");

        await screen.Find("#headline").ChangeAsync("Rower and map maker");
        await screen.Find("input[value=link_only]").ChangeAsync(true);
        await screen.Find("#slug").InputAsync("Kofi-Rows");
        screen.Find("#slug-preview").TextContent.ShouldBe("https://kettle.test/portfolios/kofi-rows");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe("/portfolio"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, "me/portfolio").ShouldHaveSingleItem().Body);
        JsonElement sent = body.RootElement;
        (sent.GetProperty("displayName").GetString(), sent.GetProperty("headline").GetString()).ShouldBe(("Kofi R", "Rower and map maker"));
        sent.GetProperty("bio").ValueKind.ShouldBe(JsonValueKind.Null);
        (sent.GetProperty("visibility").GetString(), sent.GetProperty("publicSlug").GetString()).ShouldBe(("link_only", "kofi-rows"));
    }

    [Fact]
    public async Task A_link_name_taken_is_said_and_what_was_typed_stays()
    {
        using FakeApi api = Youth().On(HttpMethod.Put, "me/portfolio", _ => FakeApi.Problem(HttpStatusCode.Conflict, "portfolio.slug_taken"));
        await StartAsync(api);
        IRenderedComponent<PortfolioSettings> screen = Render<PortfolioSettings>();
        screen.WaitForAssertion(() => screen.Find("#display-name"));
        string before = Address;

        await screen.Find("input[value=public]").ChangeAsync(true);
        await screen.Find("#slug").InputAsync("kofi");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim().ShouldBe("That link name is taken. Choose another."));
        screen.Find("#slug").GetAttribute("value").ShouldBe("kofi");
        screen.Find("input[value=public]").HasAttribute("checked").ShouldBeTrue();
        Address.ShouldBe(before);
    }

    // ---- a playlist --------------------------------------------------------------------------

    private static string Started(string state = "not_started", string? reflection = null) => $$"""
        {"playlistId":"{{P.River}}","slug":"river-walk","title":"Watershed Explorer","organisation":"Kettle Parks","isOrdered":true,
         "startedAt":"2026-12-06T10:00:00Z","completedAt":null,"awardedAssertionId":null,"description":null,"completionBadge":"Watershed Explorer",
         "steps":[
           {"step":{{P.RiverSteps[0]}},"state":"{{state}}","available":true,"reflection":{{(reflection is null ? "null" : $"\"{reflection}\"")}},"reviewNote":null,
            "completedAt":{{(state == "completed" ? "\"2026-12-06T10:05:00Z\"" : "null")}}},
           {"step":{{P.RiverSteps[1]}},"state":"not_started","available":{{(state == "completed" ? "true" : "false")}},"reflection":null,"reviewNote":null,"completedAt":null}]}
        """;

    private const string Reflection = "Mayfly nymphs under the stones, and a crayfish.";

    [Fact]
    public async Task A_playlist_started_then_a_reflection_written_send_what_was_pressed_and_typed()
    {
        using FakeApi api = Youth()
            .Json(HttpMethod.Get, "me/playlists", "[]")
            .Json(HttpMethod.Get, "public/playlists/river-walk", P.Public(P.River, "river-walk", "Watershed Explorer", string.Join(",", P.RiverSteps[0], P.RiverSteps[1])))
            .Json(HttpMethod.Post, $"playlists/{P.River}/enroll", Started())
            .Json(HttpMethod.Put, $"me/playlists/{P.River}/steps/{P.Think}", Started("completed", Reflection));
        await StartAsync(api);
        IRenderedComponent<Playlist> screen = Render<Playlist>(p => p.Add(c => c.Slug, "river-walk"));
        screen.WaitForAssertion(() => Button(screen, "Start this playlist"));

        await Button(screen, "Start this playlist").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("You started this playlist."));
        Shown(screen).ShouldContain("0 of 2 steps done");
        api.SentTo(HttpMethod.Post, $"playlists/{P.River}/enroll").Count.ShouldBe(1);

        string say = "#say-" + P.Think.Replace("-", "", StringComparison.Ordinal);
        await screen.Find(say).InputAsync("  " + Reflection + " ");
        Button(screen, "Mark it done").GetAttribute("type").ShouldBe("submit");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Step 1 is done."));
        Shown(screen).ShouldContain("1 of 2 steps done");
        Shown(screen).ShouldContain(Reflection);
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"me/playlists/{P.River}/steps/{P.Think}").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("reflection").GetString().ShouldBe(Reflection);
        body.RootElement.GetProperty("answers").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_playlist_that_needs_a_badge_is_refused_beside_the_start_with_no_reload()
    {
        using FakeApi api = Youth()
            .Json(HttpMethod.Get, "me/playlists", "[]")
            .Json(HttpMethod.Get, "public/playlists/map-makers", P.MapsPlaylist)
            .On(HttpMethod.Post, $"playlists/{P.Maps}/enroll", _ => FakeApi.Problem(HttpStatusCode.Forbidden, "playlists.locked"));
        await StartAsync(api);
        IRenderedComponent<Playlist> screen = Render<Playlist>(p => p.Add(c => c.Slug, "map-makers"));
        screen.WaitForAssertion(() => Button(screen, "Start this playlist"));

        await Button(screen, "Start this playlist").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe("This playlist opens to those who hold the badge it asks for."));
        screen.FindAll("[role=alert] button").ShouldBeEmpty();
        Button(screen, "Start this playlist").HasAttribute("disabled").ShouldBeFalse();
    }

    [Fact]
    public async Task A_refused_reflection_is_said_in_its_step_and_what_was_written_stays()
    {
        using FakeApi api = Youth()
            .Json(HttpMethod.Get, "me/playlists", "[" + Started() + "]")
            .On(HttpMethod.Put, $"me/playlists/{P.River}/steps/{P.Think}", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "playlists.reflection"));
        await StartAsync(api);
        IRenderedComponent<Playlist> screen = Render<Playlist>(p => p.Add(c => c.Slug, "river-walk"));
        string say = "#say-" + P.Think.Replace("-", "", StringComparison.Ordinal);
        screen.WaitForAssertion(() => screen.Find(say));

        await screen.Find(say).InputAsync("Fish.");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("li.card form [role=alert]").TextContent.Trim().ShouldBe("Write between 20 and 2,000 characters."));
        screen.Find(say).GetAttribute("value").ShouldBe("Fish.");
        Shown(screen).ShouldContain("0 of 2 steps done");
    }

    [Fact]
    public async Task A_quiz_sends_the_answer_chosen_for_each_question()
    {
        using FakeApi api = Youth()
            .Json(HttpMethod.Get, "me/playlists", P.QuizPlaylist)
            .Json(HttpMethod.Put, $"me/playlists/{P.River}/steps/{P.Quiz}", JsonDocument.Parse(P.QuizPlaylist).RootElement[0].GetRawText());
        await StartAsync(api);
        IRenderedComponent<Playlist> screen = Render<Playlist>(p => p.Add(c => c.Slug, "river-walk"));
        string id = P.Quiz.Replace("-", "", StringComparison.Ordinal);
        screen.WaitForAssertion(() => screen.Find($"#q-{id}-0-0"));

        await screen.Find($"#q-{id}-0-0").ChangeAsync(true);
        await screen.Find($"#q-{id}-1-2").ChangeAsync(true);
        await screen.Find($"#q-{id}-1-0").ChangeAsync(true);
        await screen.Find($"#q-{id}-2-1").ChangeAsync(true);
        screen.Find($"#q-{id}-1-0").HasAttribute("checked").ShouldBeTrue("the last answer chosen for a question is its answer");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => api.SentTo(HttpMethod.Put, $"me/playlists/{P.River}/steps/{P.Quiz}").Count.ShouldBe(1));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"me/playlists/{P.River}/steps/{P.Quiz}")[0].Body);
        body.RootElement.GetProperty("answers").EnumerateArray().Select(a => a.GetInt32()).ShouldBe([0, 0, 1]);
        body.RootElement.GetProperty("reflection").ValueKind.ShouldBe(JsonValueKind.Null);
    }
}

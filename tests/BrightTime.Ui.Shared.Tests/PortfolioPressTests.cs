using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.Platform;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using L = BrightTime.Ui.Shared.Tests.LearnerRecordScreenTests;
using P = BrightTime.Ui.Shared.Tests.PortfolioScreenTests;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// A young person's own record pressed (D200): goals moved on, projects sent, shown and removed,
/// records hidden, the portfolio shared and downloaded, the showcase answered, and a challenge's
/// work saved and sent. Each button sends what its route expects and the screen says what came
/// back; a refusal is said on the card or beside the button it was for, and nothing typed is lost.
/// </summary>
public sealed class PortfolioPressTests : ScreenPressTests
{
    private const string TooMany = "Too many tries. Wait a minute, then try again.";

    private static HttpResponseMessage Refused() => FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited");

    private static AngleSharp.Dom.IElement Card<TComponent>(IRenderedComponent<TComponent> screen, string title)
        where TComponent : IComponent =>
        screen.FindAll("li.card").Where(c => c.QuerySelector("h2, h3")?.TextContent.Trim() == title).ShouldHaveSingleItem();

    private static AngleSharp.Dom.IElement In(AngleSharp.Dom.IElement card, string says) =>
        card.QuerySelectorAll("button").Where(b => b.TextContent.Trim() == says).ShouldHaveSingleItem();

    // Goals.

    [Fact]
    public async Task A_goal_moved_on_sends_it_whole_with_its_new_status_and_a_refusal_is_said_on_its_card()
    {
        bool refuse = true;
        using FakeApi api = SignedIn("youth")
            .Json(HttpMethod.Get, "me/goals", L.GoalList)
            .On(HttpMethod.Put, $"me/goals/{L.Walk}", _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.OK, $$"""
                {"id":"{{L.Walk}}","title":"Lead a river walk","detail":"For the younger group","targetTermId":"{{L.Rivers}}","target":"Rivers",
                 "targetDate":"2027-06-01","status":"achieved","createdAt":"2026-10-01T12:00:00Z","achievedAt":"2026-11-02T12:00:00Z"}
                """));
        await StartAsync(api);
        IRenderedComponent<Goals> screen = Render<Goals>();
        screen.WaitForAssertion(() => Card(screen, "Lead a river walk"));

        await In(Card(screen, "Lead a river walk"), "I did it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Card(screen, "Lead a river walk").QuerySelector("[role=alert]")!.TextContent.Trim().ShouldBe(TooMany));
        screen.FindAll("[role=alert]").ShouldHaveSingleItem().QuerySelector("button").ShouldBeNull(
            "it was said with the page's notice, whose retry reloads (found here, D200)");

        refuse = false;
        await In(Card(screen, "Lead a river walk"), "I did it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Now: Done"));
        Card(screen, "Lead a river walk").TextContent.ShouldContain("Done");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"me/goals/{L.Walk}")[^1].Body);
        body.RootElement.GetProperty("title").GetString().ShouldBe("Lead a river walk");
        body.RootElement.GetProperty("detail").GetString().ShouldBe("For the younger group");
        body.RootElement.GetProperty("targetTermId").GetString().ShouldBe(L.Rivers);
        body.RootElement.GetProperty("targetDate").GetString().ShouldBe("2027-06-01");
        body.RootElement.GetProperty("status").GetString().ShouldBe("achieved");
    }

    // Projects.

    private const string Mussels = "e0000000-0000-0000-0000-000000000001";
    private const string Sketch = "e0000000-0000-0000-0000-000000000003";

    private async Task<IRenderedComponent<Projects>> ProjectsAsync(FakeApi api)
    {
        await StartAsync(api.Json(HttpMethod.Get, "me/projects", L.ProjectList).Json(HttpMethod.Get, "me/portfolio", L.Portfolio("link_only")));
        IRenderedComponent<Projects> screen = Render<Projects>();
        screen.WaitForAssertion(() => Card(screen, "Mussel map"));
        return screen;
    }

    [Fact]
    public async Task A_draft_is_sent_for_approval_and_an_approved_one_shown_and_a_refusal_is_said_on_its_card()
    {
        bool refuse = true;
        using FakeApi api = SignedIn("youth")
            .Json(HttpMethod.Post, $"me/projects/{Mussels}/submit", L.Project(Mussels, "Mussel map", "submitted"))
            .On(HttpMethod.Put, $"me/projects/{Sketch}/visibility", _ => refuse ? Refused()
                : FakeApi.Respond(HttpStatusCode.OK, L.Project(Sketch, "Boat sketch", "published", "link_only")));
        IRenderedComponent<Projects> screen = await ProjectsAsync(api);

        await In(Card(screen, "Mussel map"), "Send for approval").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Sent for approval."));
        Card(screen, "Mussel map").TextContent.ShouldContain("Sent for approval. Only you and the organisation can see it.");

        await In(Card(screen, "Boat sketch"), "Show with your link").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Card(screen, "Boat sketch").QuerySelector("[role=alert]")!.TextContent.Trim().ShouldBe(TooMany));
        screen.FindAll("[role=alert]").ShouldHaveSingleItem().QuerySelector("button").ShouldBeNull("found here, D200");

        refuse = false;
        await In(Card(screen, "Boat sketch"), "Show with your link").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Shown with your link."));
        Card(screen, "Boat sketch").TextContent.ShouldContain("Shown to anyone with your portfolio link.");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"me/projects/{Sketch}/visibility")[^1].Body);
        body.RootElement.GetProperty("visibility").GetString().ShouldBe("link_only");
    }

    [Fact]
    public async Task Removing_a_project_asks_first_and_a_refusal_is_said_on_its_card()
    {
        bool refuse = true;
        using FakeApi api = SignedIn("youth").On(HttpMethod.Delete, $"me/projects/{Sketch}",
            _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.NoContent));
        IRenderedComponent<Projects> screen = await ProjectsAsync(api);

        await In(Card(screen, "Boat sketch"), "Remove").ClickAsync(new MouseEventArgs());
        api.SentTo(HttpMethod.Delete, $"me/projects/{Sketch}").ShouldBeEmpty("it asks first");
        await In(Card(screen, "Boat sketch"), "Yes, remove it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Card(screen, "Boat sketch").QuerySelector("[role=alert]")!.TextContent.Trim().ShouldBe(TooMany));

        await In(Card(screen, "Boat sketch"), "Remove").ClickAsync(new MouseEventArgs());
        refuse = false;
        await In(Card(screen, "Boat sketch"), "Yes, remove it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Project removed."));
        screen.FindAll("li.card h3").Select(h => h.TextContent.Trim()).ShouldNotContain("Boat sketch");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
    }

    // The portfolio.

    private async Task<IRenderedComponent<Portfolio>> PortfolioAsync(FakeApi api)
    {
        await StartAsync(api.Json(HttpMethod.Get, "me/portfolio", P.Portfolio()).Json(HttpMethod.Get, "me/badges", P.Badges));
        IRenderedComponent<Portfolio> screen = Render<Portfolio>();
        screen.WaitForAssertion(() => Card(screen, "Junior Rowing"));
        return screen;
    }

    [Fact]
    public async Task Hiding_a_record_says_so_and_a_refusal_is_said_on_its_card()
    {
        bool refuse = true;
        using FakeApi api = SignedIn("youth").On(HttpMethod.Post, $"me/portfolio/participation/{P.Rowing}/hide", _ => refuse ? Refused()
            : FakeApi.Respond(HttpStatusCode.OK, P.Portfolio().Replace("\"hours\":12.5,\"source\":\"attendance\",\"isHidden\":false", "\"hours\":12.5,\"source\":\"attendance\",\"isHidden\":true", StringComparison.Ordinal)));
        IRenderedComponent<Portfolio> screen = await PortfolioAsync(api);

        await In(Card(screen, "Junior Rowing"), "Hide").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Card(screen, "Junior Rowing").QuerySelector("[role=alert]")!.TextContent.Trim().ShouldBe(TooMany));
        screen.FindAll("[role=alert]").ShouldHaveSingleItem().QuerySelector("button").ShouldBeNull("found here, D200");

        refuse = false;
        await In(Card(screen, "Junior Rowing"), "Hide").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Hidden."));
        Card(screen, "Junior Rowing").ClassName.ShouldBe("card hidden-record");
        In(Card(screen, "Junior Rowing"), "Show again");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
    }

    [Fact]
    public async Task The_link_and_badges_go_to_the_phone_and_a_download_is_shared_or_its_refusal_said()
    {
        ShareSheet sheet = new();
        Browser browser = new();
        Services.AddSingleton<IShareService>(sheet);
        Services.AddSingleton<IExternalLauncher>(browser);
        bool refuse = true;
        using FakeApi api = SignedIn("youth").On(HttpMethod.Post, "me/portfolio/export", _ =>
        {
            if (refuse)
            {
                return Refused();
            }

            HttpResponseMessage pdf = new(HttpStatusCode.OK) { Content = new ByteArrayContent([0x25, 0x50, 0x44, 0x46]) };
            pdf.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            pdf.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "portfolio.pdf" };
            return pdf;
        });
        IRenderedComponent<Portfolio> screen = await PortfolioAsync(api);
        AppEndpoints endpoints = Services.GetRequiredService<AppEndpoints>();

        await screen.Find("section[aria-labelledby=who]").QuerySelectorAll("button").First(b => b.TextContent.Trim() == "Share").ClickAsync(new MouseEventArgs());
        await Button(screen, "Open the page").ClickAsync(new MouseEventArgs());
        await In(Card(screen, "River Surveyor"), "Check it").ClickAsync(new MouseEventArgs());
        await In(Card(screen, "River Surveyor"), "Share").ClickAsync(new MouseEventArgs());

        sheet.Shared.ShouldBe(new[]
        {
            ("Kofi R: portfolio", endpoints.Portfolio("kofi-rows")),
            ("River Surveyor", new Uri("https://kettle.test/badges/abc")),
        });
        browser.Opened.ShouldBe(new[] { endpoints.Portfolio("kofi-rows"), new Uri("https://kettle.test/badges/abc") });
        Card(screen, "First Aid").QuerySelectorAll("button").Select(b => b.TextContent.Trim()).ShouldBe(new[] { "Check it" }, "a revoked badge isn't shared");

        await Button(screen, "Printable portfolio (PDF)").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("section[aria-labelledby=download] [role=alert]").TextContent.Trim().ShouldBe(TooMany));
        MemoryFileShare files = (MemoryFileShare)Services.GetRequiredService<IFileShare>();
        files.Shared.ShouldBeEmpty();

        refuse = false;
        await Button(screen, "Printable portfolio (PDF)").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Your file is ready to save or send."));
        (string title, DownloadedFile file) = files.Shared.ShouldHaveSingleItem();
        title.ShouldBe("Printable portfolio (PDF)");
        file.FileName.ShouldBe("portfolio.pdf");
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/portfolio/export")[^1].Body);
        body.RootElement.GetProperty("format").GetString().ShouldBe("pdf");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
    }

    // The showcase.

    private const string Asked = "5b5b0000-0000-0000-0000-0000000005b1";
    private const string OnShow = "5b5b0000-0000-0000-0000-0000000005b2";

    private static string Entry(string id, string title, string state) => $$"""
        {"id":"{{id}}","kind":"project","title":"{{title}}","body":"What I made.","caption":null,"orgName":"Kettle Rowing","state":"{{state}}",
         "displayName":"Kofi R","authorName":null,"proposedAt":"2026-11-01T12:00:00Z","shownAt":{{(state == "shown" ? "\"2026-11-02T12:00:00Z\"" : "null")}},
         "endedAt":null,"endedByAuthor":{{(state == "taken_down" ? "true" : "false")}},"reason":null}
        """;

    [Fact]
    public async Task A_showcase_answer_and_a_take_down_are_sent_and_a_refusal_is_said_on_its_card()
    {
        Browser browser = new();
        Services.AddSingleton<IExternalLauncher>(browser);
        bool refuse = true;
        bool answered = false;
        bool takenDown = false;
        using FakeApi api = SignedIn("youth")
            .On(HttpMethod.Get, "me/showcase", _ => FakeApi.Respond(HttpStatusCode.OK,
                $"[{Entry(Asked, "Mussel map", answered ? "shown" : "waiting")},{Entry(OnShow, "Race report", takenDown ? "taken_down" : "shown")}]"))
            .On(HttpMethod.Post, $"me/showcase/{Asked}/answer", _ =>
            {
                if (refuse)
                {
                    return Refused();
                }

                answered = true;
                return FakeApi.Respond(HttpStatusCode.OK, Entry(Asked, "Mussel map", "shown"));
            })
            .On(HttpMethod.Post, $"me/showcase/{OnShow}/take-down", _ =>
            {
                takenDown = true;
                return FakeApi.Respond(HttpStatusCode.NoContent);
            });
        await StartAsync(api);
        IRenderedComponent<PortfolioShowcase> screen = Render<PortfolioShowcase>();
        screen.WaitForAssertion(() => Card(screen, "Mussel map"));

        await In(Card(screen, "Mussel map"), "Yes, show it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Card(screen, "Mussel map").QuerySelector("[role=alert]")!.TextContent.Trim().ShouldBe(TooMany));

        refuse = false;
        await In(Card(screen, "Mussel map"), "Yes, show it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("It's in the showcase."));
        Card(screen, "Mussel map").TextContent.ShouldContain("as Kofi R.");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
        using (JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"me/showcase/{Asked}/answer")[^1].Body))
        {
            body.RootElement.GetProperty("show").GetBoolean().ShouldBeTrue();
        }

        await In(Card(screen, "Race report"), "Open the showcase").ClickAsync(new MouseEventArgs());
        browser.Opened.ShouldHaveSingleItem().ShouldBe(Services.GetRequiredService<AppEndpoints>().Showcase);

        await In(Card(screen, "Race report"), "Take it down").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Card(screen, "Race report").TextContent.ShouldContain("You took it down."));
        screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("You took it down.");
    }

    // A challenge.

    private const string Group = "5a5a0000-0000-0000-0000-0000000005a5";
    private const string Task1 = "c4c40000-0000-0000-0000-000000000c41";

    private static string Work(string body, string state, string refusedFor = "null") => $$"""
        {"id":"c5c50000-0000-0000-0000-000000000c51","authorName":null,"mine":true,"body":"{{body}}","state":"{{state}}",
         "submittedAt":{{(state == "submitted" ? "\"2026-11-02T12:00:00Z\"" : "null")}},"updatedAt":"2026-11-02T12:00:00Z","refusedFor":{{refusedFor}},"feedback":[]}
        """;

    private static string ChallengeJson(string? mine) => $$"""
        {"id":"{{Task1}}","spaceId":"{{Group}}","spaceName":"Rowing crew","orgName":"Kettle Rowing","title":"Map the river","brief":"Draw the river from the dock.",
         "status":"open","dueAt":null,"setAt":"2026-11-01T12:00:00Z","canSubmit":{{(mine is null || !mine.Contains("\"submitted\"", StringComparison.Ordinal) ? "true" : "false")}},
         "canReview":false,"mine":{{mine ?? "null"}},"submissions":[],"rubric":null}
        """;

    private async Task<IRenderedComponent<ChallengeDetail>> ChallengeAsync(FakeApi api)
    {
        await StartAsync(api);
        IRenderedComponent<ChallengeDetail> screen = Render<ChallengeDetail>(p => p.Add(c => c.SpaceId, Guid.Parse(Group)).Add(c => c.Id, Guid.Parse(Task1)));
        screen.WaitForAssertion(() => screen.Find("#work"));
        return screen;
    }

    [Fact]
    public async Task Work_is_saved_then_sent_and_what_screening_keeps_back_is_said_with_the_words_kept()
    {
        string? mine = null;
        using FakeApi api = SignedIn("youth")
            .On(HttpMethod.Get, $"spaces/{Group}/challenges/{Task1}", _ => FakeApi.Respond(HttpStatusCode.OK, ChallengeJson(mine)))
            .On(HttpMethod.Put, $"spaces/{Group}/challenges/{Task1}/submission", request =>
            {
                using JsonDocument sent = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                string body = sent.RootElement.GetProperty("body").GetString()!;
                bool send = sent.RootElement.GetProperty("send").GetBoolean();
                mine = !send ? Work(body, "draft")
                    : body.Contains("555", StringComparison.Ordinal) ? Work(body, "draft", """["phone"]""")
                    : Work(body, "submitted");
                return FakeApi.Respond(HttpStatusCode.OK, mine);
            });
        IRenderedComponent<ChallengeDetail> screen = await ChallengeAsync(api);

        await screen.Find("#work").InputAsync(new ChangeEventArgs { Value = "A map. Call 555 0100 with questions." });
        await Button(screen, "Save for later").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Saved. Only you can see it until you send it."));

        await Button(screen, "Send it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice.error[role=alert]").TextContent.ShouldBe("Not sent: take out a phone number, then send it again."));
        screen.FindAll("p.notice[role=status]").ShouldBeEmpty();
        screen.Find("#work").GetAttribute("value").ShouldBe("A map. Call 555 0100 with questions.");

        await screen.Find("#work").InputAsync(new ChangeEventArgs { Value = "A map of the river." });
        await Button(screen, "Send it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Sent. The staff will look at it."));
        screen.FindAll("#work").ShouldBeEmpty("sent work isn't changed");
        screen.Find("div.body").TextContent.ShouldBe("A map of the river.");
        IReadOnlyList<SentRequest> puts = api.SentTo(HttpMethod.Put, $"spaces/{Group}/challenges/{Task1}/submission");
        puts.Select(p => p.Body.Contains("\"send\":true", StringComparison.Ordinal)).ShouldBe(new[] { false, true, true });
    }

    [Fact]
    public async Task Checking_for_feedback_keeps_what_was_typed_since_and_a_refused_save_keeps_it_too()
    {
        using FakeApi api = SignedIn("youth")
            .Json(HttpMethod.Get, $"spaces/{Group}/challenges/{Task1}", ChallengeJson(Work("First go.", "draft")))
            .On(HttpMethod.Put, $"spaces/{Group}/challenges/{Task1}/submission", _ => Refused());
        IRenderedComponent<ChallengeDetail> screen = await ChallengeAsync(api);
        screen.WaitForAssertion(() => screen.Find("#work").GetAttribute("value").ShouldBe("First go.", "the saved work fills the box"));

        await screen.Find("#work").InputAsync(new ChangeEventArgs { Value = "Second go, longer." });
        await Button(screen, "Check for feedback").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => api.SentTo(HttpMethod.Get, $"spaces/{Group}/challenges/{Task1}").Count.ShouldBe(2));
        screen.Find("#work").GetAttribute("value").ShouldBe("Second go, longer.", "the reload put the saved copy over it (found here, D200)");

        await Button(screen, "Save for later").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe(TooMany));
        screen.Find("[role=alert]").QuerySelector("button").ShouldBeNull();
        screen.Find("#work").GetAttribute("value").ShouldBe("Second go, longer.");
    }
}

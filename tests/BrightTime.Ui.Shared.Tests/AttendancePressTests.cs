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
using C = BrightTime.Ui.Shared.Tests.CheckInScreenTests;
using K = BrightTime.Ui.Shared.Tests.ChildPortfolioScreenTests;
using R = BrightTime.Ui.Shared.Tests.OfflineRosterTests;
using S = BrightTime.Ui.Shared.Tests.SurveyScreenTests;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// Taking part pressed (D200): a roster taken, marked and sent, and the phone set up for it; a
/// check-in code shown again once it runs out; a survey answered; a child's portfolio downloaded.
/// Each button sends what its route expects and the screen says what came back; a refusal is said
/// beside the button it was for, and nothing chosen is lost.
/// </summary>
public sealed class AttendancePressTests : ScreenPressTests
{
    private const string TooMany = "Too many tries. Wait a minute, then try again.";

    private static HttpResponseMessage Refused() => FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited");

    // The roster.

    private static readonly string Staff = $$"""
        {"id":"0b3c8f5e-0000-0000-0000-000000000002","userName":"staff@example.net","accountKind":"adult","locale":null,"roles":["program_staff"],
         "permissions":["attendance.view_roster","attendance.record","attendance.offline_sync"],"organisations":[{"organisationId":"{{R.Org}}","role":"staff"}]}
        """;

    private async Task<IRenderedComponent<Pages.Attendance>> RosterAsync(FakeApi api)
    {
        Services.AddSingleton<TimeProvider>(new R.Clock());
        await StartAsync(api
            .Json(HttpMethod.Get, "me", Staff)
            .Json(HttpMethod.Get, $"org/{R.Org}/attendance/meetings", $$"""
                [{"listingId":"{{R.Listing}}","title":"Robotics Club","startsAt":"{{R.Meeting:O}}","endsAt":"{{R.Meeting.AddHours(1):O}}"}]
                """));
        IRenderedComponent<Pages.Attendance> screen = Render<Pages.Attendance>();
        screen.WaitForAssertion(() => Button(screen, "Take roster"));
        return screen;
    }

    private static AngleSharp.Dom.IElement Mark(IRenderedComponent<Pages.Attendance> screen, string name, string says) =>
        screen.FindAll("ul.roster > li").Where(li => li.TextContent.Contains(name, StringComparison.Ordinal)).ShouldHaveSingleItem()
            .QuerySelectorAll("button").Where(b => b.TextContent.Trim() == says).ShouldHaveSingleItem();

    [Fact]
    public async Task A_roster_is_taken_marked_and_sent_and_a_refused_take_is_said_beside_its_meeting()
    {
        int rosters = 0;
        (FakeApi api, R.Server server) = R.Fake();
        using (api)
        {
            string roster = "";
            api.On(HttpMethod.Get, $"org/{R.Org}/listings/{R.Listing}/roster", _ =>
                ++rosters == 1 ? Refused() : FakeApi.Respond(HttpStatusCode.OK, roster));
            roster = $$"""
                {"listingId":"{{R.Listing}}","occurrenceStartsAt":"{{R.Meeting:O}}","occurrenceEndsAt":"{{R.Meeting.AddHours(1):O}}",
                 "lines":[{"enrollmentId":"{{R.Zara}}","displayName":"Zara K.","recordId":null,"state":null},
                          {"enrollmentId":"{{R.Yusuf}}","displayName":"Yusuf K.","recordId":null,"state":null}]}
                """;
            IRenderedComponent<Pages.Attendance> screen = await RosterAsync(api);

            await Button(screen, "Take roster").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => Button(screen, "Take roster").PreviousElementSibling!.TextContent.Trim().ShouldBe(TooMany));
            screen.FindAll("[role=alert]").ShouldHaveSingleItem().QuerySelector("button").ShouldBeNull(
                "it was said with the page's notice, whose retry reloads the meetings (found here, D200)");

            await Button(screen, "Take roster").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => Mark(screen, "Zara K.", "Present"));
            await Mark(screen, "Zara K.", "Present").ClickAsync(new MouseEventArgs());
            await Mark(screen, "Yusuf K.", "Late").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => Mark(screen, "Yusuf K.", "Late").GetAttribute("aria-pressed").ShouldBe("true"));
            Mark(screen, "Zara K.", "Present").GetAttribute("aria-pressed").ShouldBe("true");
            Mark(screen, "Zara K.", "Late").GetAttribute("aria-pressed").ShouldBe("false");
            Shown(screen).ShouldContain("2 marks waiting to send");

            await Button(screen, "Send now").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => screen.Find("section.sending p[role=status]").TextContent.ShouldBe("Sent 2 marks."));
            JsonElement batch = server.Batches.ShouldHaveSingleItem();
            batch.GetProperty("items").EnumerateArray()
                .Select(i => (i.GetProperty("enrollmentId").GetGuid(), i.GetProperty("state").GetString()!))
                .OrderBy(i => i.Item2, StringComparer.Ordinal)
                .ShouldBe(new[] { (R.Yusuf, "late"), (R.Zara, "present") });
            screen.FindAll("[role=alert]").ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task A_phone_not_set_up_is_set_up_with_its_name_and_a_refusal_is_said_with_the_roster_open()
    {
        bool refuse = true;
        (FakeApi api, R.Server server) = R.Fake();
        using (api)
        {
            server.BatchProblem = "device.unknown";
            api.On(HttpMethod.Post, $"org/{R.Org}/kiosk-devices", _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.Created, "{}"));
            IRenderedComponent<Pages.Attendance> screen = await RosterAsync(api);
            await Button(screen, "Take roster").ClickAsync(new MouseEventArgs());
            screen.WaitForAssertion(() => Mark(screen, "Zara K.", "Absent"));
            await Mark(screen, "Zara K.", "Absent").ClickAsync(new MouseEventArgs());

            await Button(screen, "Send now").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => Button(screen, "Set up phone"));
            await screen.FindAll("label").Where(l => l.TextContent.Contains("Name for this phone", StringComparison.Ordinal)).ShouldHaveSingleItem()
                .QuerySelector("input")!.ChangeAsync(new ChangeEventArgs { Value = " Front desk phone " });
            await Button(screen, "Set up phone").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => Button(screen, "Set up phone").PreviousElementSibling!.TextContent.Trim().ShouldBe(TooMany,
                "with a roster open the refusal was said nowhere (found here, D200)"));

            refuse = false;
            server.BatchProblem = null;
            await Button(screen, "Set up phone").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => screen.Find("section.sending p[role=status]").TextContent.ShouldBe("Sent 1 mark."));
            screen.FindAll("button").Where(b => b.TextContent.Trim() == "Set up phone").ShouldBeEmpty();
            using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"org/{R.Org}/kiosk-devices")[^1].Body);
            body.RootElement.GetProperty("label").GetString().ShouldBe("Front desk phone");
            body.RootElement.GetProperty("deviceId").GetString().ShouldBe(
                server.Batches[^1].GetProperty("deviceId").GetString(), "the phone is set up under the id its marks are sent with");
        }
    }

    // A check-in code.

    [Fact]
    public async Task A_code_that_ran_out_is_replaced_and_a_refusal_never_brings_the_old_one_back()
    {
        int issued = 0;
        bool refuse = false;
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "me/attendance/activities", C.Activities)
            .On(HttpMethod.Post, "me/attendance/badges", _ => refuse ? Refused()
                : FakeApi.Respond(HttpStatusCode.OK, C.Code(++issued == 1 ? 6 : 120)));
        await StartAsync(api);
        IRenderedComponent<CheckInCode> screen = Render<CheckInCode>(p => p.Add(c => c.EnrollmentId, Guid.Parse(C.Kofi)));
        screen.WaitForAssertion(() => screen.Find(".qr-frame"));

        // Six seconds, less the five kept back, so it runs out in about one.
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("This code has run out."));
        screen.FindAll(".qr-frame").ShouldBeEmpty();

        refuse = true;
        await Button(screen, "Show a new code").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.ShouldContain(TooMany));
        screen.FindAll(".qr-frame").ShouldBeEmpty("a refusal restarted the clock for the dead code, and its QR came back (found here, D200)");
        screen.Find("p.notice[role=status]").TextContent.ShouldBe("This code has run out.");

        refuse = false;
        await Button(screen, "Show a new code").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find(".qr-frame"));
        screen.Find("p.countdown").TextContent.ShouldStartWith("1:5");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
        api.SentTo(HttpMethod.Post, "me/attendance/badges").Select(s => s.Body)
            .ShouldAllBe(b => b.Contains($"\"enrollmentId\":\"{C.Kofi}\"", StringComparison.Ordinal));
    }

    // A survey.

    [Fact]
    public async Task A_survey_sends_what_was_chosen_and_a_refusal_keeps_every_answer()
    {
        bool refuse = true;
        using FakeApi api = SignedIn("youth")
            .Json(HttpMethod.Get, $"surveys/{S.Waiting}", S.Form)
            .On(HttpMethod.Post, $"surveys/{S.Waiting}/responses", _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.NoContent));
        await StartAsync(api);
        IRenderedComponent<AnswerSurvey> screen = Render<AnswerSurvey>(p => p.Add(c => c.Id, Guid.Parse(S.Waiting)));
        screen.WaitForAssertion(() => Button(screen, "Send my answers"));

        await screen.FindAll("fieldset")[0].QuerySelectorAll("input")[1].ChangeAsync(new ChangeEventArgs { Value = "on" });
        await screen.FindAll("fieldset")[1].QuerySelectorAll("input")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        await screen.FindAll("fieldset")[2].QuerySelectorAll("input")[3].ChangeAsync(new ChangeEventArgs { Value = "on" });
        await screen.Find("select").ChangeAsync(new ChangeEventArgs { Value = S.Hood });
        await Button(screen, "Send my answers").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe(TooMany));
        screen.FindAll("fieldset")[0].QuerySelectorAll("input")[1].HasAttribute("checked").ShouldBeTrue("the choice stays");

        refuse = false;
        await Button(screen, "Send my answers").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p[role=status]").TextContent.ShouldBe("Your answers are in. They don't say who you are."));
        IReadOnlyList<SentRequest> sent = api.SentTo(HttpMethod.Post, $"surveys/{S.Waiting}/responses");
        sent.Count.ShouldBe(2);
        sent[1].Body.ShouldBe(sent[0].Body, "the second send is the same answers");
        using JsonDocument body = JsonDocument.Parse(sent[1].Body);
        body.RootElement.GetProperty("neighbourhood").GetString().ShouldBe(S.Hood);
        JsonElement answers = body.RootElement.GetProperty("answers");
        answers.GetProperty("q1").GetProperty("choice").GetString().ShouldBe("o2");
        answers.GetProperty("q2").GetProperty("choices").EnumerateArray().Select(c => c.GetString()).ShouldBe(new[] { "cost" });
        answers.GetProperty("q3").GetProperty("scale").GetInt32().ShouldBe(4);
    }

    // A child's portfolio.

    [Fact]
    public async Task A_childs_portfolio_is_downloaded_or_its_refusal_said_and_a_badge_checked()
    {
        Browser browser = new();
        Services.AddSingleton<IExternalLauncher>(browser);
        bool refuse = true;
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, $"children/{K.ChildId}", K.Child())
            .Json(HttpMethod.Get, $"children/{K.ChildId}/portfolio", K.Portfolio)
            .On(HttpMethod.Post, $"children/{K.ChildId}/portfolio/export", _ =>
            {
                if (refuse)
                {
                    return Refused();
                }

                HttpResponseMessage pdf = new(HttpStatusCode.OK) { Content = new ByteArrayContent([0x25, 0x50, 0x44, 0x46]) };
                pdf.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                pdf.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "nia-portfolio.pdf" };
                return pdf;
            });
        await StartAsync(api);
        IRenderedComponent<ChildPortfolio> screen = Render<ChildPortfolio>(p => p.Add(c => c.Id, Guid.Parse(K.ChildId)));
        screen.WaitForAssertion(() => Button(screen, "Printable portfolio (PDF)"));

        await Button(screen, "Check it").ClickAsync(new MouseEventArgs());
        browser.Opened.ShouldHaveSingleItem().ShouldBe(new Uri("https://kettle.example.org/badges/pond-dipper-1"));

        await Button(screen, "Printable portfolio (PDF)").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("section[aria-labelledby=download] [role=alert]").TextContent.Trim().ShouldBe(TooMany));
        MemoryFileShare files = (MemoryFileShare)Services.GetRequiredService<IFileShare>();
        files.Shared.ShouldBeEmpty();

        refuse = false;
        await Button(screen, "Printable portfolio (PDF)").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Your file is ready to save or send."));
        (string title, DownloadedFile file) = files.Shared.ShouldHaveSingleItem();
        title.ShouldBe("Printable portfolio (PDF)");
        file.FileName.ShouldBe("nia-portfolio.pdf");
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"children/{K.ChildId}/portfolio/export")[^1].Body);
        body.RootElement.GetProperty("format").GetString().ShouldBe("pdf");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
    }
}

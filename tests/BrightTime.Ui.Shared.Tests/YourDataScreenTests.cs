using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.State;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// Your data in the app (D163), from a stand-in API: a copy for oneself and for each verified child
/// profile (not a claimed one, nor one still waiting), what's been asked with its answer, a copy
/// while it's kept and once it's gone; and the client's requests, its zip read as sent, and the
/// step-up's bare 403 told apart from a coded refusal. Deleting (D164): one's own account and each
/// verified child profile, offered until it's asked; one asked for shows its day, what holds it,
/// and keeping it while it can still be kept.
/// </summary>
public sealed class YourDataScreenTests
{
    internal const string Wren = "da000000-0000-0000-0000-0000000000a1";
    internal const string Kit = "da000000-0000-0000-0000-0000000000a2";
    internal const string Ola = "da000000-0000-0000-0000-0000000000a3";
    internal const string Copy = "da000000-0000-0000-0000-0000000000c1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static string Child(string id, string name, string kind, string link) => $$"""
        {"id":"{{id}}","givenName":"{{name}}","birthMonth":"2017-04","accountKind":"{{kind}}","status":"active",
         "link":{"id":"{{id}}","relationship":"parent","status":"{{link}}","verificationMethod":null,"verifiedAt":null},
         "consents":[],"capabilities":{{FakeApi.Capabilities}}}
        """;

    internal static readonly string Children = $"[{Child(Wren, "Wren", "child", "verified")},{Child(Kit, "Kit", "youth", "verified")},{Child(Ola, "Ola", "child", "pending")}]";

    internal const string Requests = $$"""
        [{"id":"{{Copy}}","kind":"export","state":"completed","forChild":true,"subjectName":"Wren","details":null,"note":null,
          "createdAt":"2026-12-02T15:00:00Z","dueAt":"2027-01-01T15:00:00Z","closedAt":"2026-12-02T15:00:00Z","availableUntil":"2026-12-09T15:00:00Z"},
         {"id":"da000000-0000-0000-0000-0000000000c2","kind":"export","state":"completed","forChild":false,"subjectName":null,"details":null,"note":null,
          "createdAt":"2026-11-01T15:00:00Z","dueAt":"2026-12-01T15:00:00Z","closedAt":"2026-11-01T15:00:00Z","availableUntil":null},
         {"id":"da000000-0000-0000-0000-0000000000c3","kind":"correct","state":"rejected","forChild":false,"subjectName":null,
          "details":"My household size should be 3.","note":"You can change it yourself under Household.",
          "createdAt":"2026-11-20T15:00:00Z","dueAt":"2026-12-20T15:00:00Z","closedAt":"2026-11-21T15:00:00Z","availableUntil":null},
         {"id":"da000000-0000-0000-0000-0000000000c4","kind":"correct","state":"received","forChild":false,"subjectName":null,
          "details":"My phone number is out of date.","note":null,
          "createdAt":"2026-12-01T15:00:00Z","dueAt":"2026-12-31T15:00:00Z","closedAt":null,"availableUntil":null}]
        """;

    private static FakeApi SignedIn(string requests = Requests) => new FakeApi()
        .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
        .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
        .Json(HttpMethod.Get, "me", FakeApi.Me("adult"))
        .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
        .Json(HttpMethod.Get, "children", Children)
        .Json(HttpMethod.Get, "me/subject-requests", requests);

    [Fact]
    public async Task A_guardian_sees_copies_for_themselves_and_their_verified_child_profiles_and_what_they_asked()
    {
        using FakeApi api = SignedIn();
        string html = Shown(await RenderAsync<YourData>(api));

        html.ShouldNotContain("app.data.");
        html.ShouldContain("Get a copy of my data");
        html.ShouldContain("Get a copy of Wren's data");
        html.ShouldNotContain("Get a copy of Kit's data", Case.Sensitive, "a young person with their own account asks for theirs");
        html.ShouldNotContain("Ola", Case.Sensitive, "not until the link is verified");
        html.ShouldContain("<option value=\"" + Wren + "\">Wren</option>");

        html.ShouldContain("Copy of your data · Wren");
        html.ShouldContain("You can download it until ");
        html.ShouldContain(">Download</button>");
        html.ShouldContain("This copy has been removed. You can make a new one.");
        html.ShouldContain("My household size should be 3.");
        html.ShouldContain("You can change it yourself under Household.");
        html.ShouldContain("Not corrected");
        html.ShouldContain("Waiting · answer by ");
        html.Split(">Withdraw</button>").Length.ShouldBe(2, "only the open one can be withdrawn");

        html.ShouldContain(">Delete my account</button>");
        html.ShouldContain(">Delete Wren's profile</button>");
        html.ShouldNotContain("Delete Kit's profile");
        html.ShouldNotContain("Keep my account");
    }

    [Fact]
    public async Task A_deletion_asked_for_shows_its_day_what_holds_it_and_how_to_keep_the_account()
    {
        const string Deletions = $$"""
            [{"id":"da000000-0000-0000-0000-0000000000d1","kind":"delete","state":"received","forChild":false,"subjectName":null,"details":null,"note":null,
              "createdAt":"2026-12-01T15:00:00Z","dueAt":"2026-12-15T15:00:00Z","closedAt":null,"availableUntil":null,"heldFor":["household","safety"]},
             {"id":"da000000-0000-0000-0000-0000000000d2","kind":"delete","state":"in_progress","forChild":true,"subjectName":"Wren","details":null,"note":null,
              "createdAt":"2026-11-01T15:00:00Z","dueAt":"2026-11-15T15:00:00Z","closedAt":null,"availableUntil":null}]
            """;
        using FakeApi api = SignedIn(Deletions);
        string html = Shown(await RenderAsync<YourData>(api));

        html.ShouldNotContain("app.data.");
        html.ShouldContain("Deleting the account");
        html.ShouldContain("Waiting · to be deleted on ");
        html.ShouldContain("It has to wait. Someone in your household is in an activity, or waiting for a place.");
        html.ShouldContain("It has to wait while a safety matter is looked at.");
        html.ShouldContain(">Keep my account</button>");
        html.ShouldNotContain("Keep this profile", Case.Sensitive, "once it's being carried out it can't be kept");
        html.ShouldNotContain(">Delete my account</button>", Case.Sensitive, "already asked");
        html.ShouldNotContain(">Delete Wren's profile</button>", Case.Sensitive, "already asked");
        html.ShouldNotContain(">Withdraw</button>");
    }

    [Fact]
    public async Task An_idle_households_deletion_says_the_county_asked_and_can_be_kept()
    {
        const string Idle = """
            [{"id":"da000000-0000-0000-0000-0000000000d3","kind":"delete","state":"received","forChild":false,"subjectName":null,"details":null,"note":null,
              "createdAt":"2026-12-01T15:00:00Z","dueAt":"2026-12-31T15:00:00Z","closedAt":null,"availableUntil":null,"idle":true}]
            """;
        using FakeApi api = SignedIn(Idle);
        string html = Shown(await RenderAsync<YourData>(api));

        html.ShouldNotContain("app.data.");
        html.ShouldContain("The county asked for this: nobody in your household had signed in, applied or been enrolled for three years.");
        html.ShouldContain(">Keep my account</button>");
    }

    [Fact]
    public async Task Nothing_asked_yet_says_so()
    {
        using FakeApi api = SignedIn("[]");
        Shown(await RenderAsync<YourData>(api)).ShouldContain("You haven't asked for anything yet.");
    }

    [Fact]
    public async Task The_client_asks_downloads_and_tells_the_step_up_from_a_refusal()
    {
        string? sent = null;
        bool stale = false;
        using FakeApi api = SignedIn()
            .On(HttpMethod.Post, "me/subject-requests", r =>
            {
                sent = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return stale
                    ? FakeApi.Respond(HttpStatusCode.Forbidden)
                    : FakeApi.Problem(HttpStatusCode.Conflict, "subject_request.too_soon");
            })
            .On(HttpMethod.Get, $"me/subject-requests/{Copy}/copy", _ =>
            {
                HttpResponseMessage zip = new(HttpStatusCode.OK) { Content = new ByteArrayContent([0x50, 0x4b, 3, 4]) };
                zip.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                zip.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "brighttime-data-2026-12-02.zip" };
                return zip;
            });
        await using ServiceProvider app = api.Services();
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        (await app.GetRequiredService<AppSession>().SignInAsync("parent@example.net", "pw", Ct)).ShouldBeNull();
        BrightTimeApi client = app.GetRequiredService<BrightTimeApi>();

        ApiResult<SubjectRequestInfo> refused = await client.AskSubjectRequestAsync("export", Guid.Parse(Wren), null, Ct);
        refused.Problem!.Code.ShouldBe("subject_request.too_soon");
        using (JsonDocument body = JsonDocument.Parse(sent!))
        {
            body.RootElement.GetProperty("kind").GetString().ShouldBe("export");
            body.RootElement.GetProperty("childId").GetGuid().ShouldBe(Guid.Parse(Wren));
        }

        stale = true;
        ApiProblem stepUp = (await client.AskSubjectRequestAsync("correct", null, "My phone number is out of date.", Ct)).Problem!;
        YourData.SignInAgain(stepUp).ShouldBeTrue("a bare 403 is the step-up");
        YourData.SignInAgain(refused.Problem!).ShouldBeFalse();
        YourData.SignInAgain(new ApiProblem(ApiProblem.Prefix + "subject_request.child_claimed", null, 403)).ShouldBeFalse("a coded 403 is a refusal, and is said");

        DownloadedFile file = (await client.SubjectCopyAsync(Guid.Parse(Copy), Ct)).Value!;
        (file.ContentType, file.FileName, file.Bytes.Length).ShouldBe(("application/zip", "brighttime-data-2026-12-02.zip", 4));
    }

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    private static async Task<string> RenderAsync<TComponent>(FakeApi api)
        where TComponent : IComponent
    {
        await using ServiceProvider app = api.Services(s => s.AddSingleton<NavigationManager, TestNavigation>());
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        (await app.GetRequiredService<AppSession>().SignInAsync("parent@example.net", "pw", Ct)).ShouldBeNull();
        await using HtmlRenderer renderer = new(app, app.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<TComponent>(ParameterView.Empty);
            await root.QuiescenceTask;
            return root.ToHtmlString();
        });
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://app.test/", "https://app.test/");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }
}

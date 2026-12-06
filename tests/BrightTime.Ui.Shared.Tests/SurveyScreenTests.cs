using System.Net;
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
/// Youth surveys in the app (D140), from a stand-in API: the open ones listed (one answered), the
/// Home card for the one waiting, the survey's questions with the county's barriers named in the
/// app's words and the neighbourhoods to choose from, and an answer sent with no age band and
/// nothing naming the young person.
/// </summary>
public sealed class SurveyScreenTests
{
    internal const string Waiting = "5a5a0000-0000-0000-0000-0000000000a1";
    private const string Done = "5a5a0000-0000-0000-0000-0000000000a2";
    internal const string Hood = "5a5a0000-0000-0000-0000-0000000000d1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal const string Form = $$"""
        {"id":"{{Waiting}}","kind":"youth_voice","title":"Your weekends","intro":"Two minutes.","closesAt":null,
         "questions":[{"key":"q1","kind":"single","text":"Is there enough to do?","required":true,"options":[{"key":"o1","text":"Yes"},{"key":"o2","text":"No"}]},
                      {"key":"q2","kind":"barriers","text":"What stops you?","required":false,"options":[{"key":"cost","text":""},{"key":"transportation","text":""}]},
                      {"key":"q3","kind":"scale","text":"How safe do you feel?","required":false,"options":[]}],
         "neighbourhoods":[{"id":"{{Hood}}","name":"Riverside"}]}
        """;

    private static FakeApi Fake(List<JsonElement> sent) => new FakeApi()
        .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
        .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
        .Json(HttpMethod.Get, "me", FakeApi.Me("youth"))
        .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
        .Json(HttpMethod.Get, "surveys", $$"""
            [{"id":"{{Waiting}}","title":"Your weekends","closesAt":"2026-12-20T05:00:00Z","answered":false},
             {"id":"{{Done}}","title":"Parks","closesAt":null,"answered":true}]
            """)
        .Json(HttpMethod.Get, $"surveys/{Waiting}", Form)
        .On(HttpMethod.Post, $"surveys/{Waiting}/responses", request =>
        {
            sent.Add(JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.Clone());
            return FakeApi.Respond(HttpStatusCode.NoContent);
        });

    [Fact]
    public async Task The_open_surveys_are_listed_answered_once_and_sent_without_naming_anyone()
    {
        List<JsonElement> sent = [];
        using FakeApi api = Fake(sent);
        await using ServiceProvider app = api.Services(s => s.AddSingleton<NavigationManager, TestNavigation>());
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        (await app.GetRequiredService<AppSession>().SignInAsync("teen@example.net", "pw", Ct)).ShouldBeNull();

        string list = await RenderAsync<Surveys>(app, null);
        list.ShouldNotContain("app.surveys.");
        list.ShouldContain("Your weekends");
        list.ShouldContain($"href=\"surveys/{Waiting}\"");
        list.ShouldContain("You've answered this one. Thank you.");
        list.ShouldNotContain($"href=\"surveys/{Done}\"");

        string home = await RenderAsync<Home>(app, null);
        home.ShouldContain("A survey is waiting for your answers.");

        string one = await RenderAsync<AnswerSurvey>(app, new Dictionary<string, object?> { ["Id"] = Guid.Parse(Waiting) });
        one.ShouldNotContain("survey.page.");
        one.ShouldNotContain("surveys.");
        one.ShouldContain("Is there enough to do? (needs an answer)");
        one.ShouldContain("Getting there");
        one.ShouldContain("Riverside");
        one.ShouldContain("Your answers don't say who you are");

        // What the app sends: the answers by question, a neighbourhood if chosen, and nothing else.
        BrightTimeApi client = app.GetRequiredService<BrightTimeApi>();
        (await client.AnswerSurveyAsync(Guid.Parse(Waiting), Guid.Parse(Hood), new Dictionary<string, SurveyAnswer>
        {
            ["q1"] = new("o2", null, null, null),
            ["q2"] = new(null, ["cost"], null, null),
            ["q3"] = new(null, null, 4, null),
        }, Ct)).IsSuccess.ShouldBeTrue();
        JsonElement body = sent.ShouldHaveSingleItem();
        body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ShouldBe(["answers", "neighbourhood"]);
        body.GetProperty("answers").GetProperty("q1").GetProperty("choice").GetString().ShouldBe("o2");
        body.GetProperty("answers").GetProperty("q3").GetProperty("scale").GetInt32().ShouldBe(4);
    }

    private static async Task<string> RenderAsync<TComponent>(ServiceProvider app, IDictionary<string, object?>? parameters)
        where TComponent : IComponent
    {
        await using HtmlRenderer renderer = new(app, app.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<TComponent>(
                parameters is null ? ParameterView.Empty : ParameterView.FromDictionary(new Dictionary<string, object?>(parameters)));
            await root.QuiescenceTask;
            return WebUtility.HtmlDecode(root.ToHtmlString());
        });
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://app.test/", "https://app.test/");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }
}

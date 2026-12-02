using System.Net;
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
/// The family dashboard and a young person's record on the app's Home (D148), from a stand-in API:
/// a card per young person with what they're in, waiting for, next on and have due, and each thing
/// to do linking to its application; and a young person's sessions, hours and badges so far.
/// </summary>
public sealed class FamilyCardsScreenTests
{
    private const string Ana = "fa000000-0000-0000-0000-0000000000a1";
    private const string Ben = "fa000000-0000-0000-0000-0000000000b1";
    private const string Offer = "fa000000-0000-0000-0000-0000000000c1";
    private const string Draft = "fa000000-0000-0000-0000-0000000000c2";
    private const string L1 = "fa000000-0000-0000-0000-0000000000d1";
    private const string L2 = "fa000000-0000-0000-0000-0000000000d2";
    private const string L3 = "fa000000-0000-0000-0000-0000000000d3";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Overview = $$"""
        [{"memberId":"{{Ana}}","firstName":"Ana",
          "enrolled":[{"listingId":"{{L1}}","title":"Robotics","position":null}],
          "waiting":[{"listingId":"{{L2}}","title":"Swimming","position":3}],
          "next":{"listingId":"{{L1}}","title":"Robotics","startsAt":"2026-12-05T20:00:00Z"},
          "deadlines":[{"listingId":"{{L1}}","title":"Robotics","kind":"registration","dueAt":"2026-12-12T05:00:00Z","label":null}],
          "toDo":[{"kind":"offer","applicationId":"{{Offer}}","listingId":"{{L3}}","title":"Drama","count":null,"amountCents":null},
                  {"kind":"waivers","applicationId":"{{Offer}}","listingId":"{{L3}}","title":"Drama","count":2,"amountCents":null},
                  {"kind":"fee","applicationId":"{{Offer}}","listingId":"{{L3}}","title":"Drama","count":null,"amountCents":4500}]},
         {"memberId":"{{Ben}}","firstName":"Ben","enrolled":[],"waiting":[],"next":null,"deadlines":[],
          "toDo":[{"kind":"draft","applicationId":"{{Draft}}","listingId":"{{L1}}","title":"Robotics","count":null,"amountCents":null}]}]
        """;

    [Fact]
    public async Task A_family_sees_a_card_per_young_person_with_what_to_do()
    {
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
            .Json(HttpMethod.Get, "me", FakeApi.Me("adult"))
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
            .Json(HttpMethod.Get, "family-profile/overview", Overview);
        await using ServiceProvider app = api.Services(s => s.AddSingleton<NavigationManager, TestNavigation>());
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        (await app.GetRequiredService<AppSession>().SignInAsync("parent@example.net", "pw", Ct)).ShouldBeNull();

        string home = await RenderAsync<Home>(app);
        home.ShouldNotContain("app.family_cards.");
        home.ShouldContain("Your family");
        home.ShouldContain("Ana");
        home.ShouldContain("In: Robotics");
        home.ShouldContain("Waiting for Swimming: number 3 in line");
        home.ShouldContain("Next: Robotics, ");
        home.ShouldContain("Robotics: Registration deadline, ");
        home.ShouldContain("Answer the offer of a place at Drama");
        home.ShouldContain("Sign the waivers for Drama (2)");
        home.ShouldContain("Pay $45.00 for Drama");
        home.ShouldContain($"href=\"applications/{Offer}\"");
        home.ShouldContain("Finish the application for Robotics");
        home.ShouldContain($"href=\"applications/{Draft}\"");
    }

    [Fact]
    public async Task A_young_person_sees_their_record_so_far()
    {
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
            .Json(HttpMethod.Get, "me", FakeApi.Me("youth"))
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
            .Json(HttpMethod.Get, "me/portfolio", """
                {"displayName":null,"headline":null,"bio":null,"visibility":"private","publicSlug":null,"totalHours":10.5,"canShow":true,
                 "participation":[{"id":"fa000000-0000-0000-0000-0000000000e1","title":"Robotics","organisation":"Kettle Makers","startedOn":"2026-09-01","endedOn":null,
                                   "sessionsAttended":7,"hours":10.5,"source":"attendance","isHidden":false}]}
                """)
            .Json(HttpMethod.Get, "me/badges", "[{},{}]");
        await using ServiceProvider app = api.Services(s => s.AddSingleton<NavigationManager, TestNavigation>());
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        (await app.GetRequiredService<AppSession>().SignInAsync("teen@example.net", "pw", Ct)).ShouldBeNull();

        string home = await RenderAsync<Home>(app);
        home.ShouldContain("Your record so far: sessions 7, hours 10.5, badges 2.");
        home.ShouldContain("href=\"portfolio\"");
    }

    private static async Task<string> RenderAsync<TComponent>(ServiceProvider app)
        where TComponent : IComponent
    {
        await using HtmlRenderer renderer = new(app, app.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<TComponent>(ParameterView.Empty);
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

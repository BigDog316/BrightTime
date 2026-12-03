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
/// Notices about your data in the app (D165), from a stand-in API: each notice the county sent,
/// its title, the day and its words; and a line saying there are none when there are none.
/// </summary>
public sealed class SecurityNoticesScreenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeApi SignedIn(string notices) => new FakeApi()
        .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
        .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
        .Json(HttpMethod.Get, "me", FakeApi.Me("adult"))
        .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
        .Json(HttpMethod.Get, "me/security-notices", notices);

    [Fact]
    public async Task A_person_reads_the_notices_they_were_sent()
    {
        using FakeApi api = SignedIn("""
            [{"id":"5e000000-0000-0000-0000-0000000000a1","title":"Roster export left readable",
              "body":"Some of what we hold was readable by others for two days.\nIt is now removed.","sentAt":"2026-12-02T15:00:00Z"}]
            """);
        string html = Shown(await RenderAsync<SecurityNotices>(api));

        html.ShouldNotContain("app.notices.");
        html.ShouldContain("Notices about your data");
        html.ShouldContain("Roster export left readable");
        html.ShouldContain("Some of what we hold was readable by others for two days.");
        html.ShouldNotContain("There are no notices.");
    }

    [Fact]
    public async Task With_none_it_says_so()
    {
        using FakeApi api = SignedIn("[]");
        Shown(await RenderAsync<SecurityNotices>(api)).ShouldContain("There are no notices.");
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

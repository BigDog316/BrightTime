using System.Net;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Platform;
using BrightTime.Ui.Shared.State;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// A screen rendered with its events (D198): bUnit, over the app's own services and a stand-in
/// API, signed in. The other screen tests render HTML and read it; these type, press, choose and
/// submit, then read the screen again and what was sent.
/// </summary>
/// <remarks>
/// bUnit supplies the navigation manager and a JS runtime; the app's own registrations
/// (<c>AddBrightTimeApp</c>) supply the rest, with the in-memory platform services the tests
/// use elsewhere. A screen loads asynchronously, so a test waits for what it expects rather than
/// reading at once.
/// </remarks>
public abstract class ScreenPressTests : BunitContext
{
    protected ScreenPressTests()
    {
        // The screens call no JavaScript of their own; whatever a component asks of it is answered with defaults.
        JSInterop.Mode = JSRuntimeMode.Loose;

        // A suggestion waits 400 ms for typing to pause (D192); the default second is too close.
        DefaultWaitTimeout = TimeSpan.FromSeconds(5);
    }

    protected static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    /// <summary>A stand-in API that signs in as an account of this kind.</summary>
    internal static FakeApi SignedIn(string kind = "adult") => new FakeApi()
        .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
        .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
        .Json(HttpMethod.Get, "me", FakeApi.Me(kind))
        .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities);

    /// <summary>The app's services over the stand-in, started and (unless not) signed in, before anything renders.</summary>
    internal async Task StartAsync(FakeApi api, bool signIn = true)
    {
        api.AddTo(Services);
        await Services.GetRequiredService<AppState>().StartAsync(Ct);
        if (signIn)
        {
            (await Services.GetRequiredService<AppSession>().SignInAsync("parent@example.net", "pw", Ct)).ShouldBeNull();
        }
    }

    /// <summary>Where the screen has sent the app, relative to its base.</summary>
    protected string Address
    {
        get
        {
            NavigationManager navigation = Services.GetRequiredService<NavigationManager>();
            return "/" + navigation.ToBaseRelativePath(navigation.Uri);
        }
    }

    /// <summary>The one button that says this.</summary>
    protected static AngleSharp.Dom.IElement Button<TComponent>(IRenderedComponent<TComponent> screen, string says)
        where TComponent : IComponent
    {
        ArgumentNullException.ThrowIfNull(screen);
        return screen.FindAll("button").Where(b => string.Equals(b.TextContent.Trim(), says, StringComparison.Ordinal)).ShouldHaveSingleItem();
    }

    /// <summary>The screen's text as a reader sees it: entities decoded, the isolates around values dropped.</summary>
    protected static string Shown<TComponent>(IRenderedComponent<TComponent> screen)
        where TComponent : Microsoft.AspNetCore.Components.IComponent
    {
        ArgumentNullException.ThrowIfNull(screen);
        return WebUtility.HtmlDecode(screen.Markup).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);
    }

    /// <summary>A phone that agrees to pushes.</summary>
    internal sealed class Phone : IPushRegistrar
    {
        public int Asked { get; private set; }

        public Task<PushRegistration?> RegisterAsync(CancellationToken cancellationToken = default)
        {
            Asked++;
            return Task.FromResult<PushRegistration?>(new PushRegistration("android", "push-token-1"));
        }
    }

    /// <summary>The share sheet, remembering what it was handed.</summary>
    internal sealed class ShareSheet : IShareService
    {
        public List<(string Title, Uri Link)> Shared { get; } = [];

        public Task ShareAsync(string title, Uri link)
        {
            Shared.Add((title, link));
            return Task.CompletedTask;
        }
    }

    /// <summary>The system browser, remembering what it was asked to open.</summary>
    internal sealed class Browser : IExternalLauncher
    {
        public List<Uri> Opened { get; } = [];

        public Task OpenAsync(Uri link)
        {
            Opened.Add(link);
            return Task.CompletedTask;
        }
    }
}

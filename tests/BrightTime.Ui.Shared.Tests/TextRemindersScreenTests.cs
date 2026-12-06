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
/// Reminders by text in the app (D188), from a stand-in API: nothing offered until the county
/// switches them on; a young person told who has to agree; the terms, in English, before a
/// number; the reminders chosen once a phone is on file; the way there from notification
/// settings, which also say what can't reach the account (D193); and what the client sends.
/// </summary>
public sealed class TextRemindersScreenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Terms = """{"version":"2026-12-05.draft","text":"BrightTime sends the reminders you ask for.\n\nReply STOP to stop.","hash":"c0ffee"}""";

    private static string Settings(bool offered = true, string eligibility = "allowed", string? phone = null, bool deadline = false, bool session = false) => $$"""
        {"offered":{{(offered ? "true" : "false")}},"eligibility":"{{eligibility}}","phone":{{(phone is null ? "null" : $"\"{phone}\"")}},
         "choices":[{"kind":"deadline_reminder","enabled":{{(deadline ? "true" : "false")}}},{"kind":"session_reminder","enabled":{{(session ? "true" : "false")}}}],
         "terms":{{Terms}}}
        """;

    private static FakeApi SignedIn(string kind = "adult") => new FakeApi()
        .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
        .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
        .Json(HttpMethod.Get, "me", FakeApi.Me(kind))
        .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities);

    [Fact]
    public async Task Until_the_county_switches_texts_on_nothing_is_asked_for()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Get, "me/texts", Settings(offered: false));
        string html = Shown(await RenderAsync<TextReminders>(api));

        html.ShouldContain("Text reminders aren't offered here yet.");
        html.ShouldNotContain("type=\"tel\"");
        html.ShouldNotContain("account.texts.");
    }

    [Fact]
    public async Task A_young_person_is_told_their_parent_has_to_agree_first()
    {
        using FakeApi api = SignedIn("youth").Json(HttpMethod.Get, "me/texts", Settings(eligibility: "needs_guardian"));
        string html = Shown(await RenderAsync<TextReminders>(api));

        html.ShouldContain("Your parent or guardian needs to agree to messages for you before you can get texts.");
        html.ShouldNotContain("type=\"tel\"");
    }

    [Fact]
    public async Task The_terms_come_first_in_english_then_the_number_and_the_box_to_agree()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Get, "me/texts", Settings());
        string html = Shown(await RenderAsync<TextReminders>(api));

        html.ShouldNotContain("account.texts.");
        html.ShouldContain("Before you add your phone");
        html.ShouldContain("lang=\"en\"");
        html.ShouldContain("<p>BrightTime sends the reminders you ask for.</p>");
        html.ShouldContain("<p>Reply STOP to stop.</p>");
        html.IndexOf("Reply STOP to stop.", StringComparison.Ordinal).ShouldBeLessThan(html.IndexOf("type=\"tel\"", StringComparison.Ordinal), "the terms are read before the number is asked");
        html.ShouldContain("I agree to get text reminders on these terms.");
        html.ShouldContain("Text me a code");
    }

    [Fact]
    public async Task With_a_phone_on_file_it_is_shown_masked_with_the_reminders_and_a_way_to_remove_it()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Get, "me/texts", Settings(phone: "••• ••• 0142", deadline: true));
        string html = Shown(await RenderAsync<TextReminders>(api));

        html.ShouldContain("Texts go to ••• ••• 0142.");
        html.ShouldContain("When sign-up for a program closes");
        html.ShouldContain("Before a session starts");
        html.ShouldContain("Remove my phone");
        html.ShouldNotContain("type=\"tel\"");
        html.ShouldNotContain("Before you add your phone");
        System.Text.RegularExpressions.Regex.Count(html, "type=\"checkbox\" checked").ShouldBe(1, "only the deadline reminder is on");
    }

    [Fact]
    public async Task Notification_settings_lead_to_texts_only_where_they_are_offered()
    {
        const string Preferences = """{"quietFrom":null,"quietTo":null,"choices":[{"kind":"session_reminder","channel":"push","enabled":true}]}""";
        using FakeApi on = SignedIn().Json(HttpMethod.Get, "me/notification-preferences", Preferences).Json(HttpMethod.Get, "me/texts", Settings());
        Shown(await RenderAsync<NotificationPreferences>(on)).ShouldContain("<a href=\"account/texts\">Get reminders by text</a>");

        using FakeApi off = SignedIn().Json(HttpMethod.Get, "me/notification-preferences", Preferences).Json(HttpMethod.Get, "me/texts", Settings(offered: false));
        Shown(await RenderAsync<NotificationPreferences>(off)).ShouldNotContain("account/texts");

        // Texts failing to load leaves the rest of the page as it was.
        using FakeApi failing = SignedIn().Json(HttpMethod.Get, "me/notification-preferences", Preferences)
            .On(HttpMethod.Get, "me/texts", _ => FakeApi.Problem(HttpStatusCode.InternalServerError, "server"));
        string html = Shown(await RenderAsync<NotificationPreferences>(failing));
        html.ShouldNotContain("account/texts");
        html.ShouldNotContain("role=\"alert\"");
        html.ShouldContain("On your phone");
    }

    [Fact]
    public async Task Notification_settings_say_what_cant_reach_the_account_before_the_choices()
    {
        const string Held = """
            {"quietFrom":null,"quietTo":null,"held":{"reason":"under_13","channels":["email"]},
             "choices":[{"kind":"session_reminder","channel":"email","enabled":true},{"kind":"session_reminder","channel":"push","enabled":true}]}
            """;
        using FakeApi under13 = SignedIn("youth").Json(HttpMethod.Get, "me/notification-preferences", Held).Json(HttpMethod.Get, "me/texts", Settings(offered: false));
        string html = Shown(await RenderAsync<NotificationPreferences>(under13));
        html.ShouldContain("<p class=\"notice\" id=\"notifications-held\">Because you're under 13, nothing comes by email, whatever is ticked here.");
        html.IndexOf("notifications-held", StringComparison.Ordinal).ShouldBeLessThan(html.IndexOf("<form", StringComparison.Ordinal));
        System.Text.RegularExpressions.Regex.Count(html, "aria-describedby=\"notifications-held\"").ShouldBe(1, "only the email box is described by it");

        html.ShouldContain("name=\"email-often\" checked aria-describedby=\"email-often-hint\" /> As each one comes", Case.Sensitive, "as each comes until chosen otherwise (D195)");

        const string Free = """{"quietFrom":null,"quietTo":null,"held":null,"dailyEmail":true,"choices":[{"kind":"session_reminder","channel":"email","enabled":true}]}""";
        using FakeApi adult = SignedIn().Json(HttpMethod.Get, "me/notification-preferences", Free).Json(HttpMethod.Get, "me/texts", Settings(offered: false));
        string daily = Shown(await RenderAsync<NotificationPreferences>(adult));
        daily.ShouldNotContain("notifications-held");
        daily.ShouldContain("name=\"email-often\" checked aria-describedby=\"email-often-hint\" /> Once a day, in the morning");
    }

    [Fact]
    public async Task Adding_confirming_choosing_and_removing_send_what_the_routes_expect()
    {
        Dictionary<string, string> sent = [];
        HttpResponseMessage Keep(HttpRequestMessage request, string name, HttpStatusCode status, string? answer)
        {
            // Read here: the client disposes the request's content once it's sent.
            sent[name] = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            return FakeApi.Respond(status, answer);
        }

        using FakeApi api = SignedIn()
            .On(HttpMethod.Post, "me/texts/phone", r => Keep(r, "add", HttpStatusCode.Accepted, """{"expiresAt":"2026-12-05T15:10:00Z"}"""))
            .On(HttpMethod.Post, "me/texts/phone/confirm", r => Keep(r, "confirm", HttpStatusCode.OK, Settings(phone: "••• ••• 0142", deadline: true, session: true)))
            .On(HttpMethod.Put, "me/texts", r => Keep(r, "choices", HttpStatusCode.OK, Settings(phone: "••• ••• 0142", session: true)))
            .On(HttpMethod.Delete, "me/texts/phone", r => Keep(r, "remove", HttpStatusCode.NoContent, null));
        await using ServiceProvider app = api.Services();
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        (await app.GetRequiredService<AppSession>().SignInAsync("parent@example.net", "pw", Ct)).ShouldBeNull();
        BrightTimeApi client = app.GetRequiredService<BrightTimeApi>();

        (await client.SendTextCodeAsync("(518) 555-0142", "c0ffee", Ct)).IsSuccess.ShouldBeTrue();
        TextSettings added = (await client.ConfirmTextPhoneAsync("(518) 555-0142", "123456", Ct)).Value!;
        (added.Phone, added.IsAllowed, added.Choices.All(c => c.Enabled)).ShouldBe(("••• ••• 0142", true, true));
        TextSettings chosen = (await client.SetTextChoicesAsync([new TextChoice("deadline_reminder", false), new TextChoice("session_reminder", true)], Ct)).Value!;
        chosen.Choices.Single(c => c.Enabled).Kind.ShouldBe("session_reminder");
        (await client.RemoveTextPhoneAsync(Ct)).IsSuccess.ShouldBeTrue();

        using JsonDocument add = JsonDocument.Parse(sent["add"]);
        (add.RootElement.GetProperty("phone").GetString(), add.RootElement.GetProperty("termsHash").GetString()).ShouldBe(("(518) 555-0142", "c0ffee"));
        using JsonDocument confirm = JsonDocument.Parse(sent["confirm"]);
        (confirm.RootElement.GetProperty("phone").GetString(), confirm.RootElement.GetProperty("code").GetString()).ShouldBe(("(518) 555-0142", "123456"));
        using JsonDocument choices = JsonDocument.Parse(sent["choices"]);
        choices.RootElement.GetProperty("choices").EnumerateArray()
            .Select(c => (c.GetProperty("kind").GetString(), c.GetProperty("enabled").GetBoolean()))
            .ShouldBe([("deadline_reminder", false), ("session_reminder", true)]);
        sent.ShouldContainKey("remove");
    }

    /// <summary>The page's text as a reader sees it: entities decoded, and the isolates around values dropped.</summary>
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

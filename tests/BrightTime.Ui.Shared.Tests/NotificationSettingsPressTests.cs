using System.Net;
using System.Text.Json;
using BrightTime.Ui.Shared.Pages;
using Bunit;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// The app's notification settings, pressed (D198): a box ticked, daily email chosen and a quiet
/// window set are what the save sends, and the screen says it's saved (D33, D195); half a quiet
/// window is refused on the screen and nothing is sent (D193); a refused save says why and keeps
/// what was chosen. A time field's value is read with or without seconds: <c>@bind</c> read only
/// <c>HH:mm:ss</c>, so a window typed into empty fields was saved as none (found here, D198).
/// </summary>
public sealed class NotificationSettingsPressTests : ScreenPressTests
{
    private const string Route = "me/notification-preferences";

    private const string Loaded = """
        {"quietFrom":null,"quietTo":null,"dailyEmail":false,"held":null,
         "choices":[{"kind":"session_reminder","channel":"push","enabled":true},{"kind":"session_reminder","channel":"email","enabled":false}]}
        """;

    private const string Saved = """
        {"quietFrom":"21:00","quietTo":"07:00","dailyEmail":true,"held":null,
         "choices":[{"kind":"session_reminder","channel":"push","enabled":true},{"kind":"session_reminder","channel":"email","enabled":true}]}
        """;

    [Fact]
    public async Task What_is_ticked_chosen_and_set_is_what_the_save_sends()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Get, Route, Loaded).Json(HttpMethod.Put, Route, Saved);
        await StartAsync(api);
        IRenderedComponent<NotificationPreferences> screen = Render<NotificationPreferences>();
        screen.WaitForAssertion(() => screen.FindAll("form").Count.ShouldBe(1));

        await screen.FindAll("input[type=checkbox]")[1].ChangeAsync(true);
        await screen.FindAll("input[name=email-often]")[1].ChangeAsync(true);
        await screen.Find("#from").ChangeAsync("21:00");
        await screen.Find("#to").ChangeAsync("07:00");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Saved."));
        SentRequest put = api.SentTo(HttpMethod.Put, Route).ShouldHaveSingleItem();
        using JsonDocument body = JsonDocument.Parse(put.Body);
        JsonElement root = body.RootElement;
        (root.GetProperty("quietFrom").GetString(), root.GetProperty("quietTo").GetString()).ShouldBe(("21:00", "07:00"));
        root.GetProperty("dailyEmail").GetBoolean().ShouldBeTrue();
        root.GetProperty("choices").EnumerateArray()
            .Select(c => (c.GetProperty("channel").GetString(), c.GetProperty("enabled").GetBoolean()))
            .ShouldBe([("push", true), ("email", true)]);

        // Choosing again takes "Saved." away until the next save.
        await screen.FindAll("input[name=email-often]")[0].ChangeAsync(true);
        Shown(screen).ShouldNotContain("Saved.");
    }

    [Fact]
    public async Task Half_a_quiet_window_is_refused_on_the_screen_and_nothing_is_sent()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Get, Route, Loaded).Json(HttpMethod.Put, Route, Saved);
        await StartAsync(api);
        IRenderedComponent<NotificationPreferences> screen = Render<NotificationPreferences>();
        screen.WaitForAssertion(() => screen.FindAll("form").Count.ShouldBe(1));

        await screen.Find("#from").ChangeAsync("21:00");
        await screen.Find("form").SubmitAsync();

        screen.Find("[role=alert]").TextContent.ShouldBe("Set both the start and the end of quiet hours, or neither.");
        api.SentTo(HttpMethod.Put, Route).ShouldBeEmpty();

        // The other end set, the save goes; a field that sends seconds is read too.
        await screen.Find("#to").ChangeAsync("07:00:00");
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Saved."));
        screen.FindAll("[role=alert]").ShouldBeEmpty();
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, Route).ShouldHaveSingleItem().Body);
        (body.RootElement.GetProperty("quietFrom").GetString(), body.RootElement.GetProperty("quietTo").GetString()).ShouldBe(("21:00", "07:00"));
    }

    [Fact]
    public async Task A_refused_save_says_why_and_keeps_what_was_chosen()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Get, Route, Loaded)
            .On(HttpMethod.Put, Route, _ => FakeApi.Problem(HttpStatusCode.BadRequest, "preferences.quiet_hours"));
        await StartAsync(api);
        IRenderedComponent<NotificationPreferences> screen = Render<NotificationPreferences>();
        screen.WaitForAssertion(() => screen.FindAll("form").Count.ShouldBe(1));

        await screen.FindAll("input[type=checkbox]")[1].ChangeAsync(true);
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Set both the start and the end of quiet hours, or neither."));
        Shown(screen).ShouldNotContain("Saved.");
        screen.FindAll("input[type=checkbox]")[1].HasAttribute("checked").ShouldBeTrue("the box stays ticked");
        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeFalse("the save can be pressed again");
    }
}

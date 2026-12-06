using System.Net;
using System.Text.Json;
using BrightTime.Ui.Shared.Pages;
using Bunit;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// Reminders by text in the app, pressed (D198): asking for a code without agreeing to the terms
/// is refused on the screen; a phone typed and agreed to gets a code, the code confirms it, the
/// choices save, and the phone is removed, each sending what its route expects (D188, D189); a
/// wrong code is said beside the field, and starting over goes back to the number.
/// </summary>
public sealed class TextRemindersPressTests : ScreenPressTests
{
    private const string Terms = """{"version":"2026-12-05.draft","text":"BrightTime sends the reminders you ask for.\n\nReply STOP to stop.","hash":"c0ffee"}""";

    private static string Settings(string? phone = null, bool deadline = false, bool session = false) => $$"""
        {"offered":true,"eligibility":"allowed","phone":{{(phone is null ? "null" : $"\"{phone}\"")}},
         "choices":[{"kind":"deadline_reminder","enabled":{{(deadline ? "true" : "false")}}},{"kind":"session_reminder","enabled":{{(session ? "true" : "false")}}}],
         "terms":{{Terms}}}
        """;

    [Fact]
    public async Task A_phone_is_added_by_its_code_then_chosen_for_and_removed()
    {
        string current = Settings();
        using FakeApi api = SignedIn()
            .On(HttpMethod.Get, "me/texts", _ => FakeApi.Respond(HttpStatusCode.OK, current))
            .Json(HttpMethod.Post, "me/texts/phone", """{"expiresAt":"2026-12-05T15:10:00Z"}""", HttpStatusCode.Accepted)
            .Json(HttpMethod.Post, "me/texts/phone/confirm", Settings(phone: "••• ••• 0142", deadline: true, session: true))
            .Json(HttpMethod.Put, "me/texts", Settings(phone: "••• ••• 0142", session: true))
            .On(HttpMethod.Delete, "me/texts/phone", _ =>
            {
                current = Settings();
                return FakeApi.Respond(HttpStatusCode.NoContent);
            });
        await StartAsync(api);
        IRenderedComponent<TextReminders> screen = Render<TextReminders>();
        screen.WaitForAssertion(() => screen.Find("#phone"));

        // The number and the terms agreed: a code is asked for.
        await screen.Find("#phone").ChangeAsync(" (518) 555-0142 ");
        await screen.Find("input[type=checkbox]").ChangeAsync(true);
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => screen.Find("#code"));
        Shown(screen).ShouldContain("We sent a 6-digit code to your phone. It works for 10 minutes.");
        using (JsonDocument add = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/texts/phone").ShouldHaveSingleItem().Body))
        {
            (add.RootElement.GetProperty("phone").GetString(), add.RootElement.GetProperty("termsHash").GetString()).ShouldBe(("(518) 555-0142", "c0ffee"));
        }

        // The code confirms it: the phone is on file, every reminder ticked.
        await screen.Find("#code").ChangeAsync("123456");
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Your phone is added."));
        Shown(screen).ShouldContain("Texts go to ••• ••• 0142.");
        using (JsonDocument confirm = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/texts/phone/confirm").ShouldHaveSingleItem().Body))
        {
            (confirm.RootElement.GetProperty("phone").GetString(), confirm.RootElement.GetProperty("code").GetString()).ShouldBe(("(518) 555-0142", "123456"));
        }

        // One reminder unticked and saved.
        await screen.FindAll("input[type=checkbox]")[0].ChangeAsync(false);
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Your choices are saved."));
        using (JsonDocument choices = JsonDocument.Parse(api.SentTo(HttpMethod.Put, "me/texts").ShouldHaveSingleItem().Body))
        {
            choices.RootElement.GetProperty("choices").EnumerateArray()
                .Select(c => (c.GetProperty("kind").GetString(), c.GetProperty("enabled").GetBoolean()))
                .ShouldBe([("deadline_reminder", false), ("session_reminder", true)]);
        }

        // Removed: the page loads again and offers to add one.
        await screen.Find("button[type=button]").ClickAsync(new());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Your phone is removed. We won't text you."));
        api.SentTo(HttpMethod.Delete, "me/texts/phone").Count.ShouldBe(1);
        screen.Find("#phone").GetAttribute("value").ShouldBeNullOrEmpty("the number typed before is gone");
    }

    [Fact]
    public async Task No_code_is_asked_for_until_the_terms_are_agreed()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Get, "me/texts", Settings());
        await StartAsync(api);
        IRenderedComponent<TextReminders> screen = Render<TextReminders>();
        screen.WaitForAssertion(() => screen.Find("#phone"));

        await screen.Find("#phone").ChangeAsync("(518) 555-0142");
        await screen.Find("form").SubmitAsync();

        screen.Find("[role=alert]").TextContent.ShouldBe("Check the box to agree to the terms first.");
        api.SentTo(HttpMethod.Post, "me/texts/phone").ShouldBeEmpty();
        screen.Find("#phone").GetAttribute("value").ShouldBe("(518) 555-0142", "what was typed stays");
    }

    [Fact]
    public async Task A_wrong_code_is_said_beside_the_field_and_starting_over_goes_back_to_the_number()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "me/texts", Settings())
            .Json(HttpMethod.Post, "me/texts/phone", """{"expiresAt":"2026-12-05T15:10:00Z"}""", HttpStatusCode.Accepted)
            .On(HttpMethod.Post, "me/texts/phone/confirm", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "texts.code_wrong"));
        await StartAsync(api);
        IRenderedComponent<TextReminders> screen = Render<TextReminders>();
        screen.WaitForAssertion(() => screen.Find("#phone"));
        await screen.Find("#phone").ChangeAsync("(518) 555-0142");
        await screen.Find("input[type=checkbox]").ChangeAsync(true);
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => screen.Find("#code"));

        await screen.Find("#code").ChangeAsync("999999");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("#texts-error").TextContent.ShouldBe("That code isn't right. Check the text and try again."));
        screen.Find("#code").GetAttribute("aria-describedby").ShouldBe("texts-error");

        await screen.Find("button[type=button]").ClickAsync(new());
        screen.Find("#phone");
        screen.FindAll("#code").ShouldBeEmpty();
        screen.FindAll("#texts-error").ShouldBeEmpty();
    }
}

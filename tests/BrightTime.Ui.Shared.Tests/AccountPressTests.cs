using System.Net;
using System.Text.Json;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.Platform;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// The account screens, pressed (D199): signing in, asking for a password link, making an
/// account and adding a passkey send what was typed and show what came back; a refusal is said on
/// the screen and what was typed stays.
/// </summary>
public sealed class AccountPressTests : ScreenPressTests
{
    [Fact]
    public async Task Signing_in_sends_the_email_typed_and_goes_back_where_it_was_asked_from()
    {
        using FakeApi api = SignedIn();
        await StartAsync(api, signIn: false);
        Services.GetRequiredService<NavigationManager>().NavigateTo("sign-in?returnUrl=%2Faccount%2Fpasskeys");
        IRenderedComponent<SignIn> screen = Render<SignIn>();

        await screen.Find("#email").ChangeAsync(" parent@example.net ");
        await screen.Find("#password").ChangeAsync("correct horse");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe("/account/passkeys"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "auth/token").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("email").GetString().ShouldBe("parent@example.net");
        body.RootElement.GetProperty("password").GetString().ShouldBe("correct horse");
        screen.FindAll("#sign-in-error").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_return_address_off_the_app_goes_home_instead()
    {
        using FakeApi api = SignedIn();
        await StartAsync(api, signIn: false);
        Services.GetRequiredService<NavigationManager>().NavigateTo("sign-in?returnUrl=%2F%2Felsewhere.example");
        IRenderedComponent<SignIn> screen = Render<SignIn>();

        await screen.Find("#email").ChangeAsync("parent@example.net");
        await screen.Find("#password").ChangeAsync("correct horse");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe("/"));
    }

    [Fact]
    public async Task A_refused_sign_in_says_so_beside_the_email_and_keeps_it()
    {
        using FakeApi api = SignedIn()
            .On(HttpMethod.Post, "auth/token", _ => FakeApi.Problem(HttpStatusCode.BadRequest, "auth.invalid_grant"));
        await StartAsync(api, signIn: false);
        IRenderedComponent<SignIn> screen = Render<SignIn>();
        string before = Address;

        await screen.Find("#email").ChangeAsync("parent@example.net");
        await screen.Find("#password").ChangeAsync("wrong");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("#sign-in-error").TextContent
            .ShouldBe("That email and password don't match an account. Check them and try again."));
        screen.Find("#email").GetAttribute("aria-describedby").ShouldBe("sign-in-error");
        screen.Find("#email").GetAttribute("value").ShouldBe("parent@example.net");
        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeFalse();
        Address.ShouldBe(before);
    }

    [Fact]
    public async Task A_forgotten_password_sends_the_email_and_says_a_link_is_on_its_way()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Post, "auth/password/forgot", "", HttpStatusCode.Accepted);
        await StartAsync(api, signIn: false);
        IRenderedComponent<ForgotPassword> screen = Render<ForgotPassword>();

        await screen.Find("#email").ChangeAsync(" parent@example.net ");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("p.notice.success").TextContent.ShouldStartWith("If an account uses that address, we've sent it a link"));
        Shown(screen).ShouldContain("The link works for 60 minutes.");
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "auth/password/forgot").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("email").GetString().ShouldBe("parent@example.net");
        screen.FindAll("form").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refused_password_link_says_why_and_keeps_the_email()
    {
        using FakeApi api = SignedIn()
            .On(HttpMethod.Post, "auth/password/forgot", _ => FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited"));
        await StartAsync(api, signIn: false);
        IRenderedComponent<ForgotPassword> screen = Render<ForgotPassword>();

        await screen.Find("#email").ChangeAsync("parent@example.net");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe("Too many tries. Wait a minute, then try again."));
        screen.FindAll("p.notice.success").ShouldBeEmpty();
        screen.Find("#email").GetAttribute("value").ShouldBe("parent@example.net");
    }

    [Fact]
    public async Task An_account_is_asked_for_with_the_birth_month_chosen_and_the_email_typed()
    {
        using FakeApi api = SignedIn().Json(HttpMethod.Post, "auth/register", "", HttpStatusCode.Accepted);
        await StartAsync(api, signIn: false);
        IRenderedComponent<Register> screen = Render<Register>();
        int year = DateTime.UtcNow.Year - 30;

        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeTrue("nothing is chosen yet");
        await screen.Find("#month").ChangeAsync("3");
        await screen.Find("#year").ChangeAsync(year.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await screen.Find("form").SubmitAsync();
        api.SentTo(HttpMethod.Post, "auth/register").ShouldBeEmpty("the age step sends nothing");

        await screen.Find("#email").ChangeAsync(" teen@example.net ");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Check your email at teen@example.net. Open the link to choose a password."));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "auth/register").ShouldHaveSingleItem().Body);
        (body.RootElement.GetProperty("email").GetString(), body.RootElement.GetProperty("birthMonth").GetString())
            .ShouldBe(("teen@example.net", $"{year}-03"));
    }

    [Fact]
    public async Task Under_13_on_the_screen_sends_nothing_and_asks_for_a_parent()
    {
        using FakeApi api = SignedIn();
        await StartAsync(api, signIn: false);
        IRenderedComponent<Register> screen = Render<Register>();

        await screen.Find("#month").ChangeAsync("1");
        await screen.Find("#year").ChangeAsync((DateTime.UtcNow.Year - 9).ToString(System.Globalization.CultureInfo.InvariantCulture));
        await screen.Find("form").SubmitAsync();

        Shown(screen).ShouldContain("Ask a parent or guardian to add you from their own account.");
        screen.FindAll("#email").ShouldBeEmpty();
        api.SentTo(HttpMethod.Post, "auth/register").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refused_account_says_why_and_keeps_the_email_and_the_server_saying_under_13_asks_for_a_parent()
    {
        bool under13 = false;
        using FakeApi api = SignedIn().On(HttpMethod.Post, "auth/register", _ => under13
            ? FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "register.under_13")
            : FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited"));
        await StartAsync(api, signIn: false);
        IRenderedComponent<Register> screen = Render<Register>();
        await screen.Find("#month").ChangeAsync("12");
        await screen.Find("#year").ChangeAsync((DateTime.UtcNow.Year - 14).ToString(System.Globalization.CultureInfo.InvariantCulture));
        await screen.Find("form").SubmitAsync();

        await screen.Find("#email").ChangeAsync("teen@example.net");
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe("Too many tries. Wait a minute, then try again."));
        screen.Find("#email").GetAttribute("value").ShouldBe("teen@example.net");
        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeFalse();

        // The server reads the month younger than the screen did (D35): it decides.
        under13 = true;
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Ask a parent or guardian to add you from their own account."));
        screen.FindAll("#email").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_passkey_made_on_the_phone_is_sent_with_its_name_and_listed()
    {
        bool added = false;
        PhonePasskeys phone = new(new PasskeyOutcome("""{"id":"cred-1","type":"public-key"}"""));
        Services.AddSingleton<IPasskeyAuthenticator>(phone);
        using FakeApi api = SignedIn()
            .On(HttpMethod.Get, "me/passkeys", _ => FakeApi.Respond(HttpStatusCode.OK, added
                ? """[{"id":"6f1c2b9e-0000-4000-8000-000000000001","name":"Pixel","createdAt":"2026-12-06T10:00:00Z","lastUsedAt":null,"isBackedUp":true}]"""
                : "[]"))
            .Json(HttpMethod.Post, "auth/passkeys/options", """{"options":{"challenge":"abc","rp":{"id":"kettle.test"}},"state":"state-1"}""")
            .On(HttpMethod.Post, "auth/passkeys", _ =>
            {
                added = true;
                return FakeApi.Respond(HttpStatusCode.NoContent);
            });
        await StartAsync(api);
        IRenderedComponent<Passkeys> screen = Render<Passkeys>();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("You have no passkeys yet."));

        await screen.Find("#name").ChangeAsync(" Pixel ");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldStartWith("Passkey added."));
        screen.Find("li.card h2").TextContent.ShouldBe("Pixel");
        screen.Find("#name").GetAttribute("value").ShouldBeNullOrEmpty();
        using (JsonDocument options = JsonDocument.Parse(phone.Asked.ShouldHaveSingleItem()))
        {
            options.RootElement.GetProperty("challenge").GetString().ShouldBe("abc");
        }

        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "auth/passkeys").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("state").GetString().ShouldBe("state-1");
        body.RootElement.GetProperty("credential").GetProperty("id").GetString().ShouldBe("cred-1");
        body.RootElement.GetProperty("name").GetString().ShouldBe("Pixel");
    }

    [Fact]
    public async Task An_older_sign_in_is_asked_to_sign_in_again_and_a_cancelled_passkey_keeps_the_name()
    {
        PhonePasskeys phone = new(PasskeyOutcome.Declined);
        Services.AddSingleton<IPasskeyAuthenticator>(phone);
        bool stepUp = false;
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "me/passkeys", "[]")
            .On(HttpMethod.Post, "auth/passkeys/options", _ => stepUp
                ? FakeApi.Problem(HttpStatusCode.Forbidden, "auth.step_up")
                : FakeApi.Respond(HttpStatusCode.OK, """{"options":{"challenge":"abc"},"state":"state-1"}"""));
        await StartAsync(api);
        IRenderedComponent<Passkeys> screen = Render<Passkeys>();
        screen.WaitForAssertion(() => screen.Find("#name"));

        // Cancelled on the phone: nothing is sent, and the name typed stays.
        await screen.Find("#name").ChangeAsync("Pixel");
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("The passkey request was cancelled or timed out."));
        api.SentTo(HttpMethod.Post, "auth/passkeys").ShouldBeEmpty();
        screen.Find("#name").GetAttribute("value").ShouldBe("Pixel");

        // The session is too old to change how it signs in: asked to sign in again, and back here after.
        stepUp = true;
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("To keep your account safe, sign in again before you change your passkeys."));
        screen.FindAll("p.notice[role=status]").ShouldBeEmpty();
        await screen.Find("p.notice + button[type=button]").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Address.ShouldBe("/sign-in?returnUrl=%2Faccount%2Fpasskeys"));
    }

    /// <summary>The phone's passkeys: answers every request the same way, and keeps what it was asked.</summary>
    private sealed class PhonePasskeys(PasskeyOutcome outcome) : IPasskeyAuthenticator
    {
        public List<string> Asked { get; } = [];

        public bool IsSupported => true;

        public Task<PasskeyOutcome> CreateAsync(string optionsJson, CancellationToken cancellationToken = default)
        {
            Asked.Add(optionsJson);
            return Task.FromResult(outcome);
        }

        public Task<PasskeyOutcome> GetAsync(string optionsJson, CancellationToken cancellationToken = default) =>
            Task.FromResult(PasskeyOutcome.Failed);
    }
}

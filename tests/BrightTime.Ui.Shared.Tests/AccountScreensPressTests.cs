using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.Platform;
using BrightTime.Ui.Shared.State;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using D = BrightTime.Ui.Shared.Tests.YourDataScreenTests;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// The account's screens that act by buttons, pressed (D200): the account page, the terms, a
/// consent link, your data, what the household shares, and connected accounts. Each press sends
/// what its route expects and the screen says what came back; a refusal is said there, and what
/// was chosen or typed stays.
/// </summary>
public sealed class AccountScreensPressTests : ScreenPressTests
{
    // ---- the account page --------------------------------------------------------------------

    [Fact]
    public async Task The_language_chosen_is_the_apps_and_signing_out_forgets_the_session()
    {
        using FakeApi api = SignedIn();
        await StartAsync(api);
        IRenderedComponent<Account> screen = Render<Account>();
        screen.WaitForAssertion(() => Button(screen, "Sign out"));

        await screen.Find("#locale").ChangeAsync("es");
        Services.GetRequiredService<AppRegion>().Locale.Code.ShouldBe("es");
        screen.Render();
        screen.Find("h1").TextContent.ShouldBe("Cuenta");

        await screen.Find("#locale").ChangeAsync("en");
        screen.Render();
        await Button(screen, "Sign out").ClickAsync(new MouseEventArgs());
        Services.GetRequiredService<AppSession>().IsSignedIn.ShouldBeFalse();
        Address.ShouldBe("/");
    }

    [Fact]
    public async Task Signing_out_everywhere_refused_says_why_and_stays_signed_in()
    {
        bool refuse = true;
        using FakeApi api = SignedIn().On(HttpMethod.Delete, "me/sessions", _ => refuse
            ? FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited")
            : FakeApi.Respond(HttpStatusCode.NoContent));
        await StartAsync(api);
        IRenderedComponent<Account> screen = Render<Account>();
        screen.WaitForAssertion(() => Button(screen, "Sign out on all devices"));

        await Button(screen, "Sign out on all devices").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe("Too many tries. Wait a minute, then try again."));
        Services.GetRequiredService<AppSession>().IsSignedIn.ShouldBeTrue();

        refuse = false;
        await Button(screen, "Sign out on all devices").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Address.ShouldBe("/"));
        api.SentTo(HttpMethod.Delete, "me/sessions").Count.ShouldBe(2);
        Services.GetRequiredService<AppSession>().IsSignedIn.ShouldBeFalse();
    }

    // ---- the terms ---------------------------------------------------------------------------

    private const string Terms = """{"kind":"terms","version":"2026-12","text":"Be kind.\n\nKeep it safe.","hash":"7e57"}""";

    [Fact]
    public async Task Agreeing_sends_the_hash_of_the_words_shown_and_reads_the_capabilities_again()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "terms", Terms)
            .Json(HttpMethod.Get, "me/terms", """{"version":"2026-11","hash":"01d","acceptedAt":"2026-11-01T12:00:00Z"}""")
            .Json(HttpMethod.Post, "me/terms", """{"version":"2026-12","hash":"7e57","acceptedAt":"2026-12-06T10:00:00Z"}""");
        await StartAsync(api);
        IRenderedComponent<Terms> screen = Render<Terms>();
        screen.WaitForAssertion(() => Button(screen, "I agree"));
        int before = api.SentTo(HttpMethod.Get, "me/capabilities").Count;

        await Button(screen, "I agree").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice.success").TextContent.ShouldStartWith("You agreed to these terms on "));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/terms").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("hash").GetString().ShouldBe("7e57");
        api.SentTo(HttpMethod.Get, "me/capabilities").Count.ShouldBe(before + 1);
    }

    [Fact]
    public async Task A_refused_agreement_is_said_beside_the_button_and_terms_changed_meanwhile_are_shown_again()
    {
        bool stale = false;
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "terms", Terms)
            .Json(HttpMethod.Get, "me/terms", """{"version":"2026-11","hash":"01d","acceptedAt":null}""")
            .On(HttpMethod.Post, "me/terms", _ => FakeApi.Problem(stale ? HttpStatusCode.Conflict : HttpStatusCode.TooManyRequests, stale ? "terms.stale" : "rate_limited"));
        await StartAsync(api);
        IRenderedComponent<Terms> screen = Render<Terms>();
        screen.WaitForAssertion(() => Button(screen, "I agree"));

        await Button(screen, "I agree").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim()
            .ShouldBe("Too many tries. Wait a minute, then try again.", "a reload cleared this before (found here, D200)"));
        Button(screen, "I agree").HasAttribute("disabled").ShouldBeFalse();
        api.SentTo(HttpMethod.Get, "terms").Count.ShouldBe(1, "nothing to read again");

        stale = true;
        await Button(screen, "I agree").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => api.SentTo(HttpMethod.Get, "terms").Count.ShouldBe(2));
        screen.FindAll("[role=alert]").ShouldBeEmpty();
    }

    // ---- a consent link ----------------------------------------------------------------------

    private const string Link = D.Wren;

    private const string AccountDisclosure = """
        [{"scope":"account","version":"2026-11","text":"Wren may sign in and save activities.","hash":"acc1","methods":["email_plus"],"availableUnder13":true}]
        """;

    [Fact]
    public async Task Consent_from_the_link_sends_its_token_and_says_the_childs_account_is_ready()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "children", D.Children)
            .Json(HttpMethod.Get, "consent/disclosures", AccountDisclosure)
            .Json(HttpMethod.Post, $"guardian-links/{Link}/verify", D.Child(D.Wren, "Wren", "child", "verified"));
        await StartAsync(api);
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo($"app/guardian-links/{Link}/verify#token=tok%2D1");
        IRenderedComponent<ConsentLink> screen = Render<ConsentLink>(p => p.Add(c => c.LinkId, Guid.Parse(Link)));
        screen.WaitForAssertion(() => screen.Find("p.disclosure").TextContent.ShouldBe("Wren may sign in and save activities."));

        await Button(screen, "I agree. Give consent").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice.success").TextContent
            .ShouldBe("Thank you. ⁨Wren⁩'s account is ready to use. We've sent you an email to confirm."));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"guardian-links/{Link}/verify").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("token").GetString().ShouldBe("tok-1");
        Services.GetRequiredService<PendingConsent>().Token.ShouldBeNull("used, and forgotten");
    }

    [Fact]
    public async Task A_refused_consent_link_says_why_and_can_be_pressed_again()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "children", D.Children)
            .Json(HttpMethod.Get, "consent/disclosures", AccountDisclosure)
            .On(HttpMethod.Post, $"guardian-links/{Link}/verify", _ => FakeApi.Problem(HttpStatusCode.Gone, "consent.token_expired"));
        await StartAsync(api);
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo($"app/guardian-links/{Link}/verify#token=tok-1");
        IRenderedComponent<ConsentLink> screen = Render<ConsentLink>(p => p.Add(c => c.LinkId, Guid.Parse(Link)));
        screen.WaitForAssertion(() => Button(screen, "I agree. Give consent"));

        await Button(screen, "I agree. Give consent").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe("That consent link has run out. Ask for a new email."));
        Button(screen, "I agree. Give consent").HasAttribute("disabled").ShouldBeFalse();
        Services.GetRequiredService<PendingConsent>().Token.ShouldBe("tok-1", "kept until it works");
    }

    // ---- your data ---------------------------------------------------------------------------

    private const string Mine = "da000000-0000-0000-0000-0000000000c9";

    private static string Request(string kind, string state, bool child = false, string? until = null, string? details = null) => $$"""
        {"id":"{{Mine}}","kind":"{{kind}}","state":"{{state}}","forChild":{{(child ? "true" : "false")}},"subjectName":{{(child ? "\"Wren\"" : "null")}},
         "details":{{(details is null ? "null" : $"\"{details}\"")}},"note":null,"createdAt":"2026-12-06T10:00:00Z","dueAt":"2026-12-20T10:00:00Z",
         "closedAt":null,"availableUntil":{{(until is null ? "null" : $"\"{until}\"")}}}
        """;

    private static FakeApi Data(string requests = "[]") => SignedIn()
        .Json(HttpMethod.Get, "children", D.Children)
        .Json(HttpMethod.Get, "me/subject-requests", requests);

    [Fact]
    public async Task A_copy_asked_for_is_made_then_downloaded_and_shared()
    {
        using FakeApi api = Data()
            .Json(HttpMethod.Post, "me/subject-requests", Request("export", "completed", until: "2026-12-13T10:00:00Z"))
            .On(HttpMethod.Get, $"me/subject-requests/{Mine}/copy", _ =>
            {
                HttpResponseMessage zip = new(HttpStatusCode.OK) { Content = new ByteArrayContent([0x50, 0x4b, 3, 4]) };
                zip.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                zip.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "brighttime-data.zip" };
                return zip;
            });
        await StartAsync(api);
        IRenderedComponent<YourData> screen = Render<YourData>();
        screen.WaitForAssertion(() => Button(screen, "Get a copy of my data"));

        await Button(screen, "Get a copy of my data").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Your copy is ready."));
        using (JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/subject-requests").ShouldHaveSingleItem().Body))
        {
            body.RootElement.GetProperty("kind").GetString().ShouldBe("export");
            body.RootElement.GetProperty("childId").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        MemoryFileShare files = (MemoryFileShare)Services.GetRequiredService<IFileShare>();
        files.Shared.ShouldHaveSingleItem().File.FileName.ShouldBe("brighttime-data.zip");
    }

    [Fact]
    public async Task A_correction_sends_who_it_is_about_and_what_was_written_and_a_refusal_keeps_the_words()
    {
        bool refuse = true;
        using FakeApi api = Data().On(HttpMethod.Post, "me/subject-requests", _ => refuse
            ? FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "subject_request.details")
            : FakeApi.Respond(HttpStatusCode.Created, Request("correct", "received", child: true, details: "Wren is in grade 3.")));
        await StartAsync(api);
        IRenderedComponent<YourData> screen = Render<YourData>();
        screen.WaitForAssertion(() => screen.Find("#about"));

        await screen.Find("#about").ChangeAsync(D.Wren);
        await screen.Find("#details").ChangeAsync("Grade 3.");
        await Button(screen, "Send").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent
            .ShouldBe("Say what's wrong and what it should be, in 10 to 2,000 characters."));
        screen.Find("#details").GetAttribute("value").ShouldBe("Grade 3.");

        refuse = false;
        await screen.Find("#details").ChangeAsync("Wren is in grade 3.");
        await Button(screen, "Send").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Sent. You'll be told when the county answers."));
        Button(screen, "Send").HasAttribute("disabled").ShouldBeTrue("the box is empty again");
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/subject-requests")[^1].Body);
        (body.RootElement.GetProperty("kind").GetString(), body.RootElement.GetProperty("childId").GetString(), body.RootElement.GetProperty("details").GetString())
            .ShouldBe(("correct", D.Wren, "Wren is in grade 3."));
    }

    [Fact]
    public async Task Deleting_ones_account_asks_first_then_signs_out_and_says_when()
    {
        using FakeApi api = Data().Json(HttpMethod.Post, "me/subject-requests", Request("delete", "received"), HttpStatusCode.Created);
        await StartAsync(api);
        IRenderedComponent<YourData> screen = Render<YourData>();
        screen.WaitForAssertion(() => Button(screen, "Delete my account"));

        await Button(screen, "Delete my account").ClickAsync(new MouseEventArgs());
        api.SentTo(HttpMethod.Post, "me/subject-requests").ShouldBeEmpty();
        await Button(screen, "Yes, delete it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldStartWith("Your account will be deleted on "));
        Services.GetRequiredService<AppSession>().IsSignedIn.ShouldBeFalse();
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "me/subject-requests").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("kind").GetString().ShouldBe("delete");
    }

    [Fact]
    public async Task An_older_sign_in_is_asked_to_sign_in_again_before_a_copy()
    {
        using FakeApi api = Data().On(HttpMethod.Post, "me/subject-requests", _ => FakeApi.Respond(HttpStatusCode.Forbidden));
        await StartAsync(api);
        IRenderedComponent<YourData> screen = Render<YourData>();
        screen.WaitForAssertion(() => Button(screen, "Get a copy of my data"));

        await Button(screen, "Get a copy of my data").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Shown(screen).ShouldContain("To keep your account safe, sign in again before you change your connected accounts."));
        screen.FindAll("p.notice[role=status]").ShouldBeEmpty();
    }

    // ---- what the household shares -----------------------------------------------------------

    private const string Share = "5b5b0000-0000-0000-0000-0000000005b1";

    private const string Shares = $$"""
        [{"id":"{{Share}}","organisationId":"0a0a0000-0000-0000-0000-00000000000a","organisationName":"Kettle Rowing",
          "listingId":null,"memberIds":["{{HouseholdScreenTests.Ada}}"],"fields":["member_names"],
          "grantedAt":"2026-09-01T12:00:00Z","expiresAt":null,"revokedAt":null,"status":"active"}]
        """;

    [Fact]
    public async Task Stopping_a_share_asks_first_then_sends_and_lists_it_again_and_a_refusal_says_why()
    {
        bool refuse = true;
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "family-profile", HouseholdScreenTests.Household)
            .On(HttpMethod.Get, "family-profile/shares", _ => FakeApi.Respond(HttpStatusCode.OK, refuse ? Shares
                : Shares.Replace("\"revokedAt\":null,\"status\":\"active\"", "\"revokedAt\":\"2026-12-06T10:00:00Z\",\"status\":\"revoked\"", StringComparison.Ordinal)))
            .On(HttpMethod.Delete, $"family-profile/shares/{Share}", _ => refuse
                ? FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited")
                : FakeApi.Respond(HttpStatusCode.NoContent));
        await StartAsync(api);
        IRenderedComponent<HouseholdShares> screen = Render<HouseholdShares>();
        screen.WaitForAssertion(() => Button(screen, "Stop sharing"));

        await Button(screen, "Stop sharing").ClickAsync(new MouseEventArgs());
        await Button(screen, "Yes, stop sharing").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("ul.cards + [role=alert]").TextContent.Trim().ShouldBe("Too many tries. Wait a minute, then try again."));
        Button(screen, "Stop sharing");

        refuse = false;
        await Button(screen, "Stop sharing").ClickAsync(new MouseEventArgs());
        await Button(screen, "Yes, stop sharing").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Stopped on "));
        screen.FindAll("button").Select(b => b.TextContent.Trim()).ShouldNotContain("Stop sharing");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
        api.SentTo(HttpMethod.Delete, $"family-profile/shares/{Share}").Count.ShouldBe(2);
    }

    // ---- connected accounts ------------------------------------------------------------------

    private static string Logins(bool connected) => $$"""
        [{"key":"clever","name":"Clever","offered":true,"connectedAt":{{(connected ? "\"2026-12-06T10:00:00Z\"" : "null")}}}]
        """;

    [Fact]
    public async Task Connecting_sends_the_providers_code_with_its_verifier_and_disconnecting_sends_the_provider()
    {
        bool connected = false;
        SystemBrowser browser = new(state => new Dictionary<string, string> { ["state"] = state, ["code"] = "code-1" });
        Services.AddSingleton<IExternalAuthenticator>(browser);
        using FakeApi api = SignedIn()
            .On(HttpMethod.Get, "me/external-logins", _ => FakeApi.Respond(HttpStatusCode.OK, Logins(connected)))
            .On(HttpMethod.Post, "auth/external/connect", _ =>
            {
                connected = true;
                return FakeApi.Respond(HttpStatusCode.NoContent);
            })
            .On(HttpMethod.Delete, "me/external-logins/clever", _ =>
            {
                connected = false;
                return FakeApi.Respond(HttpStatusCode.NoContent);
            });
        await StartAsync(api);
        IRenderedComponent<Connections> screen = Render<Connections>();
        screen.WaitForAssertion(() => screen.Find("button.primary"));

        await screen.Find("button.primary").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Connected. You can now sign in with it."));
        browser.Started.ShouldHaveSingleItem().AbsolutePath.ShouldBe("/sign-in/external/app/clever/connect");
        using (JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "auth/external/connect").ShouldHaveSingleItem().Body))
        {
            body.RootElement.GetProperty("code").GetString().ShouldBe("code-1");
            body.RootElement.GetProperty("verifier").GetString()!.Length.ShouldBeGreaterThan(40);
        }

        await screen.Find("li.card button").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Disconnected. It can no longer sign in to this account."));
        api.SentTo(HttpMethod.Delete, "me/external-logins/clever").Count.ShouldBe(1);
        screen.Find("li.card button").ClassList.ShouldContain("primary", "it can be connected again");
    }

    [Fact]
    public async Task A_provider_switched_off_is_said_by_name_and_an_older_sign_in_is_asked_to_sign_in_again()
    {
        Services.AddSingleton<IExternalAuthenticator>(new SystemBrowser(state => new Dictionary<string, string> { ["state"] = state, ["error"] = "unavailable" }));
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "me/external-logins", """[{"key":"clever","name":"Clever","offered":true,"connectedAt":"2026-11-06T10:00:00Z"},{"key":"classlink","name":"ClassLink","offered":true,"connectedAt":null}]""")
            .On(HttpMethod.Delete, "me/external-logins/clever", _ => FakeApi.Respond(HttpStatusCode.Forbidden));
        await StartAsync(api);
        IRenderedComponent<Connections> screen = Render<Connections>();
        screen.WaitForAssertion(() => screen.Find("button.primary"));

        await screen.Find("button.primary").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent
            .ShouldBe("Signing in with ⁨ClassLink⁩ isn't switched on here. Sign in another way."));
        api.SentTo(HttpMethod.Post, "auth/external/connect").ShouldBeEmpty();

        await screen.FindAll("li.card button")[0].ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("To keep your account safe, sign in again before you change your connected accounts."));
        screen.FindAll("p.notice[role=status]").ShouldBeEmpty();
    }

    /// <summary>The phone's system browser: answers with what the provider would send back, given the state it was started with.</summary>
    private sealed class SystemBrowser(Func<string, Dictionary<string, string>> answer) : IExternalAuthenticator
    {
        public List<Uri> Started { get; } = [];

        public bool IsSupported => true;

        public Task<IReadOnlyDictionary<string, string>?> AuthenticateAsync(Uri start, Uri callback, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(start);
            Started.Add(start);
            string state = Uri.UnescapeDataString(start.Query.TrimStart('?').Split('&').Single(p => p.StartsWith("state=", StringComparison.Ordinal))["state=".Length..]);
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(answer(state));
        }
    }
}

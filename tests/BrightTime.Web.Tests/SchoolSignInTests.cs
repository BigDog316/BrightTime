using System.Net;
using System.Security.Cryptography;
using System.Text;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Seed;
using BrightTime.SharedKernel.Ids;
using BrightTime.Web.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// School sign-in (D162): a school's provider, offered and honoured only while the county has it
/// switched on; its portal may start a sign-in; and the app connects one through a code only the
/// app that asked can redeem. As for every provider (D17), it signs in only to an account a signed-in
/// person connected it to.
/// </summary>
/// <remarks>The admins at sorted index 47 and 48, used by no other web test.</remarks>
[Collection(ConsoleDatabase.Name)]
public sealed class SchoolSignInTests(ConsoleFixture db)
{
    private const string Key = ConsoleFixture.SchoolKey;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private string Admin(int index) => $"admin@{db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).ElementAt(index).Slug}.example.org";

    private static string NewSubject() => "school-" + Guid.NewGuid().ToString("N");

    private static string Launch(string iss) => $"/sign-in/external/{Key}/launch?iss={Uri.EscapeDataString(iss)}";

    [Fact]
    public async Task While_it_is_off_a_schools_provider_is_neither_offered_nor_started()
    {
        RequireDatabase();
        await SetSchoolAsync(false);
        (_, string challenge) = Pkce();

        using Browser browser = db.NewBrowser();
        await browser.GetAsync("/sign-in");
        browser.Html.ShouldContain("Test Identity", customMessage: "the other provider is offered");
        browser.Html.ShouldNotContain(ConsoleFixture.SchoolName);
        (await browser.PostAsync(ExternalSignIn.StartPath, null, ("provider", Key))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await browser.GetAsync(Launch(ConsoleFixture.SchoolIssuer))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await browser.GetAsync($"/sign-in/external/app/{Key}?challenge={challenge}&state=state-from-the-app-0123456789")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await browser.GetAsync($"/sign-in/external/app/{Key}/connect?challenge={challenge}&state=state-from-the-app-0123456789")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await browser.SignInAsync(Admin(47));
        await browser.GetAsync("/account/security");
        browser.Html.ShouldNotContain(ConsoleFixture.SchoolName);
        (await browser.PostAsync(ExternalSignIn.LinkPath, null, ("provider", Key))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_connected_school_account_signs_in_while_it_is_on_and_nobody_once_it_is_off()
    {
        RequireDatabase();
        string email = Admin(47);
        string subject = NewSubject();
        try
        {
            await SetSchoolAsync(true);
            (await ConnectAsync(email, subject)).ShouldBe("/account/security?external=connected");

            using (Browser browser = db.NewBrowser())
            {
                await browser.GetAsync("/sign-in");
                browser.Html.ShouldContain($"Sign in with ⁨{ConsoleFixture.SchoolName}⁩");
                HttpResponseMessage start = await browser.PostAsync(ExternalSignIn.StartPath, null, ("provider", Key));
                (await FollowCallbackAsync(browser, db.SchoolIdp.Authorize(start.Headers.Location!, subject))).ToString().ShouldBe("/provider");
            }

            // Started while on, finished after the county switched it off: refused at the finish.
            using Browser late = db.NewBrowser();
            await late.GetAsync("/sign-in");
            HttpResponseMessage started = await late.PostAsync(ExternalSignIn.StartPath, null, ("provider", Key));
            string callback = db.SchoolIdp.Authorize(started.Headers.Location!, subject);
            await SetSchoolAsync(false);
            Uri done = await FollowCallbackAsync(late, callback);
            done.ToString().ShouldBe($"/sign-in?external=unavailable&provider={Key}");
            (await late.GetAsync("/provider")).StatusCode.ShouldBe(HttpStatusCode.Redirect, "nobody is signed in");
            await late.GetAsync(done.ToString());
            late.Html.ShouldContain("isn&#x27;t switched on here");

            // The connection stays, and its owner can still see and remove it.
            using Browser owner = db.NewBrowser();
            await owner.SignInAsync(email);
            await owner.GetAsync("/account/security");
            owner.Html.ShouldContain(ConsoleFixture.SchoolName);
            owner.Html.ShouldContain("switched signing in with this off for now");
            await owner.PostAsync("/account/security", $"disconnect-{Key}");
            owner.Html.ShouldContain("Disconnected");
            (await db.ScalarAsync<long>("select count(*) from identity.app_user_login where provider_key = @s", ("s", subject))).ShouldBe(0);
        }
        finally
        {
            await SetSchoolAsync(false);
        }
    }

    [Fact]
    public async Task The_portal_starts_a_sign_in_only_with_the_providers_own_issuer()
    {
        RequireDatabase();
        string subject = NewSubject();
        try
        {
            await SetSchoolAsync(true);
            (await ConnectAsync(Admin(48), subject)).ShouldBe("/account/security?external=connected");

            using Browser browser = db.NewBrowser();
            (await browser.GetAsync(Launch("https://impostor.example.test"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await browser.GetAsync($"/sign-in/external/{Key}/launch")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await browser.GetAsync($"/sign-in/external/{FakeOidcProvider.Key}/launch?iss={Uri.EscapeDataString(FakeOidcProvider.Issuer)}"))
                .StatusCode.ShouldBe(HttpStatusCode.BadRequest, "only a school's provider is started by a portal");

            HttpResponseMessage launched = await browser.GetAsync(Launch(ConsoleFixture.SchoolIssuer + "/"));
            launched.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            launched.Headers.Location!.GetLeftPart(UriPartial.Path).ShouldBe(ConsoleFixture.SchoolIssuer + "/authorize");
            (await FollowCallbackAsync(browser, db.SchoolIdp.Authorize(launched.Headers.Location!, subject))).ToString().ShouldBe("/provider");

            // A portal that sends the person straight back with a code and no state: the code is
            // never used, and the sign-in starts again from the portal's start.
            using Browser portal = db.NewBrowser();
            HttpResponseMessage bounced = await portal.GetAsync($"/signin-oidc-{Key}?code=not-ours");
            bounced.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            bounced.Headers.Location!.ToString().ShouldBe(Launch(ConsoleFixture.SchoolIssuer));
        }
        finally
        {
            await SetSchoolAsync(false);
        }
    }

    [Fact]
    public async Task The_app_gets_a_code_for_the_identity_that_only_it_can_redeem_and_nothing_is_connected_yet()
    {
        RequireDatabase();
        string subject = NewSubject();
        (string verifier, string challenge) = Pkce();
        const string State = "state-from-the-app-0123456789";
        try
        {
            await SetSchoolAsync(true);
            Dictionary<string, string> values = Fragment(await ConnectFromAppAsync(challenge, State, subject));
            values["state"].ShouldBe(State);
            values.ShouldNotContainKey("error");

            ExternalLinkCodes codes = db.Factory.Services.GetRequiredService<ExternalLinkCodes>();
            TenantId tenant = new(db.Data.TenantId);
            (await codes.RedeemAsync(tenant, values["code"], Pkce().Verifier, Ct)).ShouldBeNull("another app's verifier");
            (await codes.RedeemAsync(tenant, values["code"], verifier, Ct)).ShouldBeNull("spent by the failed attempt");

            string fresh = Fragment(await ConnectFromAppAsync(challenge, State, subject))["code"];
            ExternalIdentity? identity = await codes.RedeemAsync(tenant, fresh, verifier, Ct);
            identity.ShouldNotBeNull();
            identity.Subject.ShouldBe(subject);
            identity.Issuer.ShouldBe(ConsoleFixture.SchoolIssuer);
            identity.Provider.ShouldBe(Key);
            identity.DisplayName.ShouldBe(ConsoleFixture.SchoolName);
            (await codes.RedeemAsync(tenant, fresh, verifier, Ct)).ShouldBeNull("once only");

            (await db.ScalarAsync<long>("select count(*) from identity.app_user_login where provider_key = @s", ("s", subject)))
                .ShouldBe(0, "the web connects nothing for the app: the signed-in app does, through the API");
            (await db.ScalarAsync<long>("select count(*) from identity.external_link_code where provider_key = @s", ("s", subject))).ShouldBe(0);

            // Switched off part-way: the app is told so, and gets no code.
            using Browser browser = db.NewBrowser();
            HttpResponseMessage start = await browser.GetAsync($"/sign-in/external/app/{Key}/connect?challenge={challenge}&state={State}");
            string callback = db.SchoolIdp.Authorize(start.Headers.Location!, subject);
            await SetSchoolAsync(false);
            await browser.GetAsync(new Uri(callback).PathAndQuery);
            Dictionary<string, string> refused = Fragment((await browser.GetAsync(ExternalSignIn.FinishPath)).Headers.Location!);
            refused["error"].ShouldBe("unavailable");
            refused.ShouldNotContainKey("code");
        }
        finally
        {
            await SetSchoolAsync(false);
        }
    }

    [Fact]
    public async Task An_organiser_who_may_change_switches_turns_school_sign_in_on_and_off()
    {
        RequireDatabase();
        try
        {
            await SetSchoolAsync(false);
            using Browser organiser = db.NewBrowser();
            await organiser.SignInAsync(BrightTime.Seed.Kettle.KettleAccounts.OrganiserEmail);
            await organiser.GetAsync("/organiser/districts");
            organiser.Html.ShouldContain("School sign-in is off for the county.");
            organiser.Html.ShouldContain(ConsoleFixture.SchoolName);
            organiser.Html.ShouldNotContain("Test Identity", customMessage: "only a school's provider is listed");

            (await organiser.PostAsync("/organiser/districts", "school", ("school", "on"))).StatusCode.ShouldBe(HttpStatusCode.Redirect);
            (await SchoolOnAsync()).ShouldBeTrue();
            await organiser.GetAsync("/organiser/districts?done=school_on");
            organiser.Html.ShouldContain("Turn school sign-in off");

            using Browser anyone = db.NewBrowser();
            await anyone.GetAsync("/sign-in");
            anyone.Html.ShouldContain(ConsoleFixture.SchoolName);

            (await organiser.PostAsync("/organiser/districts", "school", ("school", "off"))).StatusCode.ShouldBe(HttpStatusCode.Redirect);
            (await SchoolOnAsync()).ShouldBeFalse();
            (await db.ScalarAsync<long>(
                "select count(*) from platform.audit_event where action = 'platform.feature_flag.changed' and detail ->> 'integrations.school_sign_in' = 'off'"))
                .ShouldBeGreaterThan(0);
        }
        finally
        {
            await SetSchoolAsync(false);
        }
    }

    // ---- helpers ----------------------------------------------------------------------

    private Task<long> SetSchoolAsync(bool on) => db.ScalarAsync<long>(
        """
        with x as (
          insert into platform.feature_flag (tenant_id, key, is_enabled)
          values (@t, 'integrations.school_sign_in', @on)
          on conflict (tenant_id, key) do update set is_enabled = excluded.is_enabled
          returning 1)
        select count(*) from x
        """, ("t", db.Data.TenantId), ("on", on));

    private Task<bool> SchoolOnAsync() => db.ScalarAsync<bool>(
        "select coalesce((select is_enabled from platform.feature_flag where tenant_id = @t and key = 'integrations.school_sign_in'), false)",
        ("t", db.Data.TenantId));

    private async Task<string> ConnectAsync(string email, string subject)
    {
        using Browser browser = db.NewBrowser();
        await browser.SignInAsync(email);
        await browser.GetAsync("/account/security");
        browser.Html.ShouldContain(ConsoleFixture.SchoolName);
        HttpResponseMessage start = await browser.PostAsync(ExternalSignIn.LinkPath, null, ("provider", Key));
        start.StatusCode.ShouldBe(HttpStatusCode.Redirect, browser.Html);
        return (await FollowCallbackAsync(browser, db.SchoolIdp.Authorize(start.Headers.Location!, subject))).ToString();
    }

    private async Task<Uri> ConnectFromAppAsync(string challenge, string state, string subject)
    {
        using Browser browser = db.NewBrowser();
        HttpResponseMessage start = await browser.GetAsync($"/sign-in/external/app/{Key}/connect?challenge={challenge}&state={state}");
        start.StatusCode.ShouldBe(HttpStatusCode.Redirect, browser.Html);
        Uri handed = await FollowCallbackAsync(browser, db.SchoolIdp.Authorize(start.Headers.Location!, subject));
        handed.Scheme.ShouldBe("org.brighttime.app");
        return handed;
    }

    private static async Task<Uri> FollowCallbackAsync(Browser browser, string callback)
    {
        HttpResponseMessage handled = await browser.GetAsync(new Uri(callback).PathAndQuery);
        handled.StatusCode.ShouldBe(HttpStatusCode.Redirect, browser.Html);
        Uri next = handled.Headers.Location!;
        if (next.ToString() != ExternalSignIn.FinishPath)
        {
            return next;
        }

        HttpResponseMessage finished = await browser.GetAsync(next.ToString());
        finished.StatusCode.ShouldBe(HttpStatusCode.Redirect, browser.Html);
        return finished.Headers.Location!;
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    private static Dictionary<string, string> Fragment(Uri handed) =>
        handed.Fragment.TrimStart('#').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]), StringComparer.Ordinal);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

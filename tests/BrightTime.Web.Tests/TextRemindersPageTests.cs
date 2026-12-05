using System.Globalization;
using System.Net;
using System.Security.Cryptography;

namespace BrightTime.Web.Tests;

/// <summary>
/// Reminders by text on the website (D188): offered only once the county switches them on; a
/// phone added by agreeing to the terms and typing the code texted to it; the reminders chosen;
/// the phone removed.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class TextRemindersPageTests(ConsoleFixture db)
{
    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) =>
        WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    private Task<int> SwitchAsync(bool on) => db.ScalarAsync<int>(
        """
        insert into platform.feature_flag (tenant_id, key, is_enabled) values (@t, 'notify.texts', @on)
        on conflict (tenant_id, key) do update set is_enabled = excluded.is_enabled;
        select 1;
        """, ("t", db.Data.TenantId), ("on", on));

    [Fact]
    public async Task A_phone_is_added_with_the_texted_code_its_reminders_chosen_and_it_is_removed()
    {
        RequireDatabase();
        string email = $"admin@{db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).Last().Slug}.example.org";
        Guid user = await db.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", email));
        string last = RandomNumberGenerator.GetInt32(0, 10_000).ToString("D4", CultureInfo.InvariantCulture);
        string number = "+1518555" + last;
        try
        {
            using Browser browser = db.NewBrowser();
            await browser.SignInAsync(email);

            await SwitchAsync(false);
            (await browser.GetAsync("/account/texts")).StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(browser.Html).ShouldContain("Text reminders aren't offered here yet.");
            browser.Html.ShouldNotContain("name=\"phone\"");

            await SwitchAsync(true);
            await browser.GetAsync("/account/texts");
            Shown(browser.Html).ShouldContain("Message and data rates may apply.");
            browser.Html.ShouldContain("name=\"phone\"");
            browser.Html.ShouldNotContain("[account.");

            // Not agreed: no code.
            await browser.PostAsync("/account/texts", "add", ("phone", "(518) 555-" + last), ("terms", BrightTime.Modules.Identity.Contracts.TextTerms.HashHex));
            Shown(browser.Html).ShouldContain("Check the box to agree to the terms first.");
            db.Texts.Sent.ShouldNotContain(m => m.To == number);

            (await browser.PostAsync("/account/texts", "add", ("phone", "(518) 555-" + last), ("agree", "yes"),
                ("terms", BrightTime.Modules.Identity.Contracts.TextTerms.HashHex))).StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(browser.Html).ShouldContain("We sent a 6-digit code to your phone. It works for 10 minutes.");
            Shown(browser.Html).ShouldContain($"name=\"phone\" value=\"{number}\"", Case.Sensitive, "the number rides in the form, never in the address");
            string code = db.Texts.LastCodeTo(number);

            string wrong = ((int.Parse(code, CultureInfo.InvariantCulture) + 1) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            await browser.PostAsync("/account/texts", "confirm", ("phone", number), ("code", wrong));
            Shown(browser.Html).ShouldContain("That code isn't right.");
            browser.Html.ShouldContain("name=\"code\"");

            HttpResponseMessage added = await browser.PostAsync("/account/texts", "confirm", ("phone", number), ("code", code));
            added.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            added.Headers.Location!.PathAndQuery.ShouldBe("/account/texts?done=added");
            await browser.GetAsync("/account/texts?done=added");
            string page = Shown(browser.Html);
            page.ShouldContain("Your phone is added.");
            page.ShouldContain("Texts go to ••• ••• " + last + ".");
            browser.Html.ShouldContain("id=\"kind-deadline_reminder\" name=\"kind-deadline_reminder\" type=\"checkbox\" value=\"yes\" checked");

            HttpResponseMessage saved = await browser.PostAsync("/account/texts", "choices", ("kind-session_reminder", "yes"));
            saved.Headers.Location!.PathAndQuery.ShouldBe("/account/texts?done=saved");
            (await db.ScalarAsync<string>(
                    "select string_agg(notification_kind || '=' || is_enabled::text, ',' order by notification_kind) from notify.preference where user_id = @u and channel = 'sms'", ("u", user)))
                .ShouldBe("deadline_reminder=false,session_reminder=true");

            HttpResponseMessage removed = await browser.PostAsync("/account/texts", "remove");
            removed.Headers.Location!.PathAndQuery.ShouldBe("/account/texts?done=removed");
            (await db.ScalarAsync<bool>("select phone_enc is null and not phone_confirmed from identity.app_user where id = @u", ("u", user))).ShouldBeTrue();
            await browser.GetAsync("/account/texts?done=removed");
            Shown(browser.Html).ShouldContain("Your phone is removed.");
            browser.Html.ShouldContain("name=\"phone\"");
        }
        finally
        {
            await db.ScalarAsync<int>(
                """
                update identity.app_user set phone_enc = null, phone_blind_index = null, phone_confirmed = false where id = @u;
                delete from notify.preference where user_id = @u and channel = 'sms';
                delete from notify.phone_verification where user_id = @u;
                select 1;
                """, ("u", user));
        }
    }
}

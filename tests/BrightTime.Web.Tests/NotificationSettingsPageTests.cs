using System.Net;
using BrightTime.Modules.Notifications.Contracts;

namespace BrightTime.Web.Tests;

/// <summary>
/// Notification settings on the website (D191): the app's choices and quiet hours, reached from
/// the account's page, with email off until it's ticked; half a quiet window refused and nothing
/// saved; the way to text reminders shown only where the county offers them.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class NotificationSettingsPageTests(ConsoleFixture db)
{
    private const string Page = "/account/notifications";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) =>
        WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    private Task<int> SwitchTextsAsync(bool on) => db.ScalarAsync<int>(
        """
        insert into platform.feature_flag (tenant_id, key, is_enabled) values (@t, 'notify.texts', @on)
        on conflict (tenant_id, key) do update set is_enabled = excluded.is_enabled;
        select 1;
        """, ("t", db.Data.TenantId), ("on", on));

    private static string Box(string kind, string channel) => $"choice-{kind}-{channel}";

    [Fact]
    public async Task Email_is_chosen_with_quiet_hours_on_the_website_and_half_a_window_is_refused()
    {
        RequireDatabase();
        string email = $"admin@{db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).ElementAt(1).Slug}.example.org";
        Guid user = await db.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", email));
        await db.ScalarAsync<int>("delete from notify.preference where user_id = @u; select 1;", ("u", user));
        try
        {
            using Browser browser = db.NewBrowser();
            await browser.SignInAsync(email);

            await browser.GetAsync("/account/security");
            browser.Html.ShouldContain($"href=\"{Page}\"");

            await SwitchTextsAsync(false);
            (await browser.GetAsync(Page)).StatusCode.ShouldBe(HttpStatusCode.OK);
            string first = Shown(browser.Html);
            first.ShouldContain("Email is off until you turn it on.");
            browser.Html.ShouldNotContain("notifications-held", customMessage: "an adult can be sent everything");
            first.ShouldNotContain("[account.");
            first.ShouldNotContain("[app.");
            browser.Html.ShouldContain($"id=\"{Box("deadline_reminder", "email")}\" name=\"{Box("deadline_reminder", "email")}\" type=\"checkbox\" value=\"yes\" />");
            browser.Html.ShouldContain($"id=\"{Box("deadline_reminder", "push")}\" name=\"{Box("deadline_reminder", "push")}\" type=\"checkbox\" value=\"yes\" checked");
            foreach (string kind in NotificationKinds.UserConfigurable)
            {
                browser.Html.ShouldContain($"name=\"{Box(kind, "in_app")}\"");
            }

            browser.Html.ShouldNotContain("href=\"/account/texts\"", customMessage: "texts aren't offered here yet");

            Task<string> SavedAsync() => db.ScalarAsync<string>(
                """
                select coalesce(string_agg(notification_kind || '.' || channel || '=' || is_enabled::text
                    || coalesce(' ' || to_char(quiet_from_local, 'HH24:MI') || '-' || to_char(quiet_to_local, 'HH24:MI'), ''),
                    ',' order by notification_kind, channel), '')
                from notify.preference where user_id = @u and notification_kind in ('deadline_reminder', 'badge_awarded')
                """, ("u", user));

            // Half a quiet window: refused, nothing saved, and what was ticked stays ticked.
            (await browser.PostAsync(Page, "settings", (Box("deadline_reminder", "email"), "yes"), ("quiet-from", "21:00"), ("quiet-to", ""))).StatusCode
                .ShouldBe(HttpStatusCode.OK);
            Shown(browser.Html).ShouldContain("Set both the start and the end of quiet hours, or neither.");
            browser.Html.ShouldContain($"name=\"{Box("deadline_reminder", "email")}\" type=\"checkbox\" value=\"yes\" checked");
            browser.Html.ShouldContain("value=\"21:00\"");
            (await SavedAsync()).ShouldBeEmpty();

            // As each comes until chosen otherwise (D195).
            browser.Html.ShouldContain("name=\"email-often\" value=\"each\" checked");
            browser.Html.ShouldNotContain("value=\"daily\" checked");

            HttpResponseMessage saved = await browser.PostAsync(Page, "settings",
                (Box("deadline_reminder", "email"), "yes"), (Box("deadline_reminder", "push"), "yes"), (Box("deadline_reminder", "in_app"), "yes"),
                (Box("badge_awarded", "in_app"), "yes"), ("email-often", "daily"), ("quiet-from", "21:00"), ("quiet-to", "07:00"));
            saved.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            saved.Headers.Location!.PathAndQuery.ShouldBe(Page + "?done=saved");
            (await SavedAsync()).ShouldBe(
                "badge_awarded.email=false,badge_awarded.in_app=true,badge_awarded.push=false 21:00-07:00,"
                + "deadline_reminder.email=true,deadline_reminder.in_app=true,deadline_reminder.push=true 21:00-07:00");

            await browser.GetAsync(Page + "?done=saved");
            Shown(browser.Html).ShouldContain("Saved.");
            browser.Html.ShouldContain("name=\"quiet-from\" type=\"time\" value=\"21:00\"");
            browser.Html.ShouldContain($"name=\"{Box("deadline_reminder", "email")}\" type=\"checkbox\" value=\"yes\" checked");
            browser.Html.ShouldContain("name=\"email-often\" value=\"daily\" checked");
            (await db.ScalarAsync<long>("select count(*) from notify.email_digest where user_id = @u", ("u", user))).ShouldBe(1);

            await SwitchTextsAsync(true);
            await browser.GetAsync(Page);
            browser.Html.ShouldContain("href=\"/account/texts\"");
        }
        finally
        {
            await SwitchTextsAsync(false);
            await db.ScalarAsync<int>("delete from notify.preference where user_id = @u; delete from notify.email_digest where user_id = @u; select 1;", ("u", user));
        }
    }

    [Fact]
    public async Task An_account_that_cant_be_sent_email_or_pushes_is_told_so_above_the_choices()
    {
        RequireDatabase();
        Guid youth = await YouthEnrolment.AccountAsync(db, "held-notify");
        await db.ScalarAsync<int>("update identity.app_user set email_confirmed = true where id = @u; select 1;", ("u", youth));
        using Browser browser = db.NewBrowser();
        await browser.GetAsync("/dev/sign-in");
        (await browser.PostAsync("/dev/sign-in/as", null, ("userId", youth.ToString()))).StatusCode.ShouldBe(HttpStatusCode.Redirect);

        // A young person with account consent can be sent everything.
        (await browser.GetAsync(Page)).StatusCode.ShouldBe(HttpStatusCode.OK);
        browser.Html.ShouldNotContain("notifications-held");

        // Under 13: no email (D190); the phone and the inbox still.
        await db.ScalarAsync<int>("update identity.youth_capability set is_under_13 = true where user_id = @u; select 1;", ("u", youth));
        await browser.GetAsync(Page);
        string under13 = Shown(browser.Html);
        under13.ShouldContain("<p class=\"notice\" id=\"notifications-held\">Because you're under 13, nothing comes by email, whatever is ticked here.");
        under13.IndexOf("notifications-held", StringComparison.Ordinal).ShouldBeLessThan(under13.IndexOf("class=\"editor\"", StringComparison.Ordinal), "said before the choices");
        browser.Html.ShouldContain($"name=\"{Box("deadline_reminder", "email")}\" type=\"checkbox\" value=\"yes\" aria-describedby=\"notifications-held\"");
        browser.Html.ShouldContain($"name=\"{Box("deadline_reminder", "push")}\" type=\"checkbox\" value=\"yes\" checked />");

        // Without account consent: neither email nor pushes (D31).
        await db.ScalarAsync<int>("update identity.youth_capability set is_under_13 = false, has_account_consent = false where user_id = @u; select 1;", ("u", youth));
        await browser.GetAsync(Page);
        Shown(browser.Html).ShouldContain("Nothing comes by email or to your phone until a parent or guardian has agreed to your account");
        browser.Html.ShouldContain($"name=\"{Box("deadline_reminder", "push")}\" type=\"checkbox\" value=\"yes\" checked aria-describedby=\"notifications-held\"");
        browser.Html.ShouldContain($"name=\"{Box("deadline_reminder", "in_app")}\" type=\"checkbox\" value=\"yes\" checked />");

        // An address never confirmed: no email, and how to confirm it (D196).
        await db.ScalarAsync<int>(
            "update identity.youth_capability set has_account_consent = true where user_id = @u; update identity.app_user set email_confirmed = false where id = @u; select 1;",
            ("u", youth));
        await browser.GetAsync(Page);
        string unconfirmed = Shown(browser.Html);
        unconfirmed.ShouldContain("<p class=\"notice\" id=\"notifications-held\">Nothing comes by email until your email address is confirmed.");
        unconfirmed.ShouldContain("“Forgot your password?”");
        browser.Html.ShouldContain($"name=\"{Box("deadline_reminder", "email")}\" type=\"checkbox\" value=\"yes\" aria-describedby=\"notifications-held\"");
        browser.Html.ShouldContain($"name=\"{Box("deadline_reminder", "push")}\" type=\"checkbox\" value=\"yes\" checked />");
    }
}

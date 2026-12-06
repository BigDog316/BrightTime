using System.Net;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Notifications.Emails;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// The page a notification email's "Stop these emails" link opens (D190), with nobody signed in:
/// opening it asks and changes nothing; the button stops that kind of email; a link that isn't
/// good says so. A daily email's link (D195) stops every kind.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class UnsubscribePageTests(ConsoleFixture db)
{
    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) =>
        WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task The_link_asks_first_then_stops_that_kind_of_email()
    {
        RequireDatabase();
        string email = $"admin@{db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).ElementAt(1).Slug}.example.org";
        Guid user = await db.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", email));
        await db.ScalarAsync<int>(
            """
            insert into notify.preference (user_id, tenant_id, notification_kind, channel, is_enabled)
            values (@u, @t, 'deadline_reminder', 'email', true), (@u, @t, 'badge_awarded', 'email', true)
            on conflict (user_id, notification_kind, channel) do update set is_enabled = true;
            select 1;
            """, ("u", user), ("t", db.Data.TenantId));
        try
        {
            string token;
            await using (AsyncServiceScope scope = db.Factory.Services.CreateAsyncScope())
            {
                scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(db.Data.TenantId), TimeZoneInfo.Utc, Locale.English);
                token = await scope.ServiceProvider.GetRequiredService<EmailUnsubscribe>().TokenAsync(user, "deadline_reminder", TestContext.Current.CancellationToken);
            }

            Task<string> ChoicesAsync() => db.ScalarAsync<string>(
                "select string_agg(notification_kind || '=' || is_enabled::text, ',' order by notification_kind) from notify.preference where user_id = @u and channel = 'email'",
                ("u", user));

            using Browser browser = db.NewBrowser();
            string page = "/unsubscribe?t=" + Uri.EscapeDataString(token);
            (await browser.GetAsync(page)).StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(browser.Html).ShouldContain("Stop emails for: Deadline reminders?");
            browser.Html.ShouldContain("<meta name=\"robots\" content=\"noindex\"");
            (await ChoicesAsync()).ShouldBe("badge_awarded=true,deadline_reminder=true", "opening the link changes nothing");

            (await browser.PostAsync(page, "unsubscribe", ("t", token))).StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(browser.Html).ShouldContain("Done. We won't email you for: Deadline reminders.");
            browser.Html.ShouldContain("href=\"/account/notifications\"", customMessage: "the way to turn it back on, on the website (D191)");
            (await ChoicesAsync()).ShouldBe("badge_awarded=true,deadline_reminder=false");

            await browser.GetAsync("/unsubscribe?t=" + Uri.EscapeDataString(token.Replace("deadline_reminder", "badge_awarded", StringComparison.Ordinal)));
            Shown(browser.Html).ShouldContain("This link doesn't work.");
            browser.Html.ShouldNotContain("name=\"t\"");
            await browser.GetAsync("/unsubscribe");
            Shown(browser.Html).ShouldContain("This link doesn't work.");

            // A daily email's link (D195): asks about every kind, and stops them all.
            string all;
            await using (AsyncServiceScope scope = db.Factory.Services.CreateAsyncScope())
            {
                scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(db.Data.TenantId), TimeZoneInfo.Utc, Locale.English);
                all = await scope.ServiceProvider.GetRequiredService<EmailUnsubscribe>().TokenAsync(user, EmailUnsubscribe.AllKinds, TestContext.Current.CancellationToken);
            }

            string allPage = "/unsubscribe?t=" + Uri.EscapeDataString(all);
            await browser.GetAsync(allPage);
            Shown(browser.Html).ShouldContain("Stop emails for: every kind of notification?");
            (await browser.PostAsync(allPage, "unsubscribe", ("t", all))).StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(browser.Html).ShouldContain("Done. We won't email you for: every kind of notification.");
            (await db.ScalarAsync<long>("select count(*) from notify.preference where user_id = @u and channel = 'email' and is_enabled", ("u", user))).ShouldBe(0);
        }
        finally
        {
            await db.ScalarAsync<int>("delete from notify.preference where user_id = @u and channel = 'email'; select 1;", ("u", user));
        }
    }
}

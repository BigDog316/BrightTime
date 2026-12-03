using System.Net;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Identity.Rights;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// Deleting an account on the website (D167), the page both stores ask for: anyone can read how,
/// and what goes and what stays; someone signed in asks there, is signed out at once, and signing
/// in again shows the day, anything holding it, and keeping the account.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class DeleteAccountPageTests(ConsoleFixture db)
{
    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) =>
        WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task Anyone_can_read_how_to_delete_an_account_without_signing_in()
    {
        RequireDatabase();
        using Browser anyone = db.NewBrowser();
        (await anyone.GetAsync("/account/delete")).StatusCode.ShouldBe(HttpStatusCode.OK);
        string page = Shown(anyone.Html);
        page.ShouldContain("Deleting your account");
        page.ShouldContain("Account, then Your data, then Delete my account");
        page.ShouldContain("We wait 14 days");
        page.ShouldContain("What is kept, with no name on it");
        anyone.Html.ShouldContain("href=\"/sign-in?returnUrl=%2Faccount%2Fdelete\"");
        anyone.Html.ShouldNotContain("[account.");
        anyone.Html.ShouldNotContain("name=\"understood\"");
        anyone.Html.ShouldContain("href=\"/account/delete\"", Case.Sensitive, "the footer links to it");
    }

    [Fact]
    public async Task Someone_signed_in_asks_is_signed_out_and_keeps_it_by_signing_in_again()
    {
        RequireDatabase();
        string slug = db.Data.Organisations.First(o => o.Status == "approved").Slug;
        string email = $"admin@{slug}.example.org";
        Guid user = await db.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", email));
        try
        {
            using Browser browser = db.NewBrowser();
            await browser.SignInAsync(email);
            await browser.GetAsync("/account/delete");
            browser.Html.ShouldContain("name=\"understood\"");

            // Without ticking the box, nothing is asked.
            (await browser.PostAsync("/account/delete", "delete")).StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(browser.Html).ShouldContain("Tick the box to say you understand");
            (await db.ScalarAsync<long>("select count(*) from identity.subject_request where subject_user_id = @u and kind = 'delete'", ("u", user)))
                .ShouldBe(0);

            HttpResponseMessage asked = await browser.PostAsync("/account/delete", "delete", ("understood", "yes"));
            asked.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            asked.Headers.Location!.PathAndQuery.ShouldBe("/account/delete?done=asked");
            (await db.ScalarAsync<string>(
                    "select state || ':' || coalesce(array_to_string(held_for, ','), '') from identity.subject_request where subject_user_id = @u and kind = 'delete'",
                    ("u", user)))
                .ShouldBe("received:organisation", "the last owner of an organisation is held");
            (await db.ScalarAsync<long>(
                    "select count(*) from platform.job where job_type = 'identity.subject_erase' and payload->>'requestId' in (select id::text from identity.subject_request where subject_user_id = @u)",
                    ("u", user)))
                .ShouldBe(1);

            // Signed out here at once: the page now offers signing in.
            await browser.GetAsync("/account/delete?done=asked");
            Shown(browser.Html).ShouldContain("You've been signed out everywhere");
            browser.Html.ShouldContain("href=\"/sign-in?returnUrl=%2Faccount%2Fdelete\"");

            await browser.SignInAsync(email);
            await browser.GetAsync("/account/delete");
            string page = Shown(browser.Html);
            page.ShouldContain("Your account will be deleted on");
            page.ShouldContain("last owner or admin of a group");
            browser.Html.ShouldNotContain("name=\"understood\"");

            HttpResponseMessage kept = await browser.PostAsync("/account/delete", "keep",
                ("request", (await db.ScalarAsync<Guid>("select id from identity.subject_request where subject_user_id = @u and kind = 'delete'", ("u", user))).ToString()));
            kept.Headers.Location!.PathAndQuery.ShouldBe("/account/delete?done=kept");
            (await db.ScalarAsync<string>("select state from identity.subject_request where subject_user_id = @u and kind = 'delete'", ("u", user)))
                .ShouldBe("withdrawn");
            await browser.GetAsync("/account/delete?done=kept");
            Shown(browser.Html).ShouldContain("Your account is kept.");
            browser.Html.ShouldContain("name=\"understood\"");
        }
        finally
        {
            await db.ScalarAsync<long>(
                """
                with gone_jobs as (
                  delete from platform.job where job_type = 'identity.subject_erase'
                     and payload->>'requestId' in (select id::text from identity.subject_request where subject_user_id = @u)
                  returning 1),
                gone as (delete from identity.subject_request where subject_user_id = @u and kind = 'delete' returning 1)
                select (select count(*) from gone_jobs) + (select count(*) from gone)
                """, ("u", user));
        }
    }

    [Fact]
    public void The_site_asks_every_module_what_would_hold_a_deletion()
    {
        RequireDatabase();
        using IServiceScope scope = db.Factory.Services.CreateScope();
        HashSet<string> registered = new(
            scope.ServiceProvider.GetServices<ISubjectErasure>().Select(e => e.GetType().FullName!), StringComparer.Ordinal);
        scope.ServiceProvider.GetRequiredService<AccountDeletions>().ShouldNotBeNull();

        // Every module that keeps records about people has one; the API and the worker register the same.
        HashSet<string> modules = new(
            Directory.EnumerateFiles(AppContext.BaseDirectory, "BrightTime.Modules.*.dll")
                .Select(f => System.Reflection.Assembly.LoadFrom(f))
                .SelectMany(a => a.GetTypes())
                .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(ISubjectErasure).IsAssignableFrom(t))
                .Select(t => t.FullName!),
            StringComparer.Ordinal);
        modules.Count.ShouldBeGreaterThanOrEqualTo(12);
        string.Join(",", registered.Order(StringComparer.Ordinal)).ShouldBe(string.Join(",", modules.Order(StringComparer.Ordinal)));
    }
}

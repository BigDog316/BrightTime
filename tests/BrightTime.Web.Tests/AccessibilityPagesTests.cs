using System.Net;
using BrightTime.Modules.Platform.Accessibility;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// The accessibility statement and barrier reports (D169): anyone reads what the site claims and
/// what doesn't work well yet, and reports a barrier, signed in or not, with no account recorded;
/// the county's organisers read the reports, reply where an address was left, and close each,
/// which forgets the address. A provider's admin can't reach the queue.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class AccessibilityPagesTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) =>
        WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task Anyone_reads_the_statement_and_what_does_not_work_well_yet()
    {
        RequireDatabase();
        using Browser anyone = db.NewBrowser();
        (await anyone.GetAsync("/accessibility")).StatusCode.ShouldBe(HttpStatusCode.OK);
        string page = Shown(anyone.Html);
        page.ShouldContain($"{KettleSeed.DisplayName} wants everyone to be able to use BrightTime.");
        page.ShouldContain("Web Content Accessibility Guidelines, WCAG 2.2, at level AA");
        page.ShouldContain("This site partly meets that standard.");
        page.ShouldContain("We last checked this statement on");
        page.ShouldContain("What does not work well yet");
        page.ShouldContain("tested with a phone screen reader");
        anyone.Html.ShouldNotContain("[accessibility.");
        anyone.Html.ShouldContain("name=\"what\"");
        anyone.Html.ShouldContain("href=\"/accessibility\"", Case.Sensitive, "the footer links to it");
    }

    [Fact]
    public async Task A_barrier_is_reported_by_anyone_and_closed_by_an_organiser_which_forgets_the_address()
    {
        RequireDatabase();
        string what = "The date picker on the apply page can't be reached with Tab " + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using Browser anyone = db.NewBrowser();
            await anyone.GetAsync("/accessibility");

            // Too short says why, and keeps what was typed.
            (await anyone.PostAsync("/accessibility", "barrier", ("what", "Bad"), ("contact", "reader@example.org"))).StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(anyone.Html).ShouldContain("Say what got in your way, in 10 to 4,000 characters.");
            anyone.Html.ShouldContain("value=\"reader@example.org\"");

            HttpResponseMessage sent = await anyone.PostAsync("/accessibility", "barrier",
                ("what", what), ("page", "/apply"), ("tech", "NVDA with Firefox"), ("contact", "reader@example.org"));
            sent.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            sent.Headers.Location!.PathAndQuery.ShouldBe("/accessibility?sent=1");
            await anyone.GetAsync("/accessibility?sent=1");
            Shown(anyone.Html).ShouldContain("Your report was sent to the county's organisers.");

            Guid id = await db.ScalarAsync<Guid>("select id from platform.accessibility_report where what_happened = @w", ("w", what));
            (await db.ScalarAsync<string>(
                    "select state || ' ' || locale || ' ' || page || ' ' || assistive_tech || ' ' || contact_email from platform.accessibility_report where id = @id",
                    ("id", id)))
                .ShouldBe("open en /apply NVDA with Firefox reader@example.org");
            (await db.ScalarAsync<long>("select count(*) from platform.audit_event where action = @a and @id = any(subject_ids)", ("a", BarrierReports.Received), ("id", id)))
                .ShouldBe(1);

            using Browser organiser = db.NewBrowser();
            await organiser.SignInAsync(Organiser);
            (await organiser.GetAsync("/organiser/accessibility")).StatusCode.ShouldBe(HttpStatusCode.OK);
            organiser.Html.ShouldNotContain("[accessibility.");
            organiser.Html.ShouldContain("href=\"/organiser/accessibility\"", Case.Sensitive, "the console's navigation links to it");
            organiser.Html.ShouldContain("href=\"mailto:reader@example.org\"");
            Shown(organiser.Html).ShouldContain(what);
            Shown(organiser.Html).ShouldContain("NVDA with Firefox");

            string form = "close-" + id.ToString("N");
            (await organiser.PostAsync("/organiser/accessibility", form, ("outcome", "not_an_outcome"))).StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(organiser.Html).ShouldContain("Choose what came of it.");

            HttpResponseMessage closed = await organiser.PostAsync("/organiser/accessibility", form,
                ("outcome", BarrierOutcomes.Fixed), ("note", "Focus now reaches the date picker."));
            closed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            closed.Headers.Location!.PathAndQuery.ShouldBe("/organiser/accessibility?done=closed");
            (await db.ScalarAsync<string>(
                    "select state || ' ' || outcome || ' ' || coalesce(contact_email, 'forgotten') || ' ' || (closed_by is not null) from platform.accessibility_report where id = @id",
                    ("id", id)))
                .ShouldBe("closed fixed forgotten true");
            (await db.ScalarAsync<long>("select count(*) from platform.audit_event where action = @a and @id = any(subject_ids)", ("a", BarrierReports.Closed), ("id", id)))
                .ShouldBe(1);

            await organiser.GetAsync("/organiser/accessibility?done=closed");
            string after = Shown(organiser.Html);
            after.ShouldContain("Recently closed");
            after.ShouldContain("Focus now reaches the date picker.");
            organiser.Html.ShouldNotContain("mailto:reader@example.org");
            organiser.Html.ShouldNotContain($"name=\"_handler\" value=\"{form}\"");
        }
        finally
        {
            await db.ScalarAsync<long>("with gone as (delete from platform.accessibility_report where what_happened = @w returning 1) select count(*) from gone", ("w", what));
        }
    }

    [Fact]
    public async Task A_closed_report_must_keep_no_address_and_say_how_it_closed()
    {
        RequireDatabase();
        Npgsql.PostgresException refused = await Should.ThrowAsync<Npgsql.PostgresException>(() =>
            db.ScalarAsync<long>(
                """
                with made as (
                insert into platform.accessibility_report (id, tenant_id, what_happened, contact_email, locale, state, closed_at, closed_by, outcome)
                select gen_random_uuid(), t.id, 'Closed but kept the address', 'reader@example.org', 'en', 'closed', now(), gen_random_uuid(), 'fixed'
                  from platform.tenant t where t.slug = @slug
                returning 1)
                select count(*) from made
                """, ("slug", KettleSeed.TenantSlug)));
        refused.ConstraintName.ShouldBe("ck_accessibility_report_closed");
    }

    [Fact]
    public async Task A_providers_admin_cannot_reach_the_queue()
    {
        RequireDatabase();
        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage denied = await provider.GetAsync("/organiser/accessibility");
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/access-denied");
    }
}

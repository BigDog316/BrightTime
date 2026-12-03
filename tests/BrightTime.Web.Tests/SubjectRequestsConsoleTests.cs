using System.Net;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// Requests about people's data in the console (D163). A correction waits on the county's list,
/// marked late once past its due date; an organiser takes it on and answers it, and it leaves the
/// list. A request about the organiser themselves is shown but not offered to them. A provider's
/// admin can't reach the page. A deletion (D164) is listed with its day and whatever holds it, and
/// nothing to answer: the worker carries it out.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class SubjectRequestsConsoleTests(ConsoleFixture db)
{
    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    private Task<Guid> AskAsync(Guid subject, string details, int daysAgo) =>
        db.ScalarAsync<Guid>(
            """
            insert into identity.subject_request (id, tenant_id, subject_user_id, requested_by_user_id, kind, details, verified_at, due_at, created_at)
            values (gen_random_uuid(), @t, @s, @s, 'correct', @d, now() - make_interval(days => @a), now() - make_interval(days => @a) + interval '30 days',
                    now() - make_interval(days => @a))
            returning id
            """, ("t", db.Data.TenantId), ("s", subject), ("d", details), ("a", daysAgo));

    [Fact]
    public async Task An_organiser_takes_on_a_correction_and_answers_it()
    {
        RequireDatabase();
        string tag = Guid.NewGuid().ToString("N")[..8];
        Guid moderator = await db.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", KettleAccounts.ModeratorEmail));
        Guid late = await AskAsync(moderator, $"My phone number is out of date ({tag}, late).", daysAgo: 31);
        Guid fresh = await AskAsync(moderator, $"My display name is spelt wrongly ({tag}).", daysAgo: 1);
        Guid own = await AskAsync(KettleAccounts.OrganiserId, $"My title should read Network Organiser ({tag}).", daysAgo: 1);

        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(KettleAccounts.OrganiserEmail);
        (await organiser.GetAsync("/organiser/subject-requests")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("[subject_requests.");
        organiser.Html.ShouldContain("href=\"/organiser/subject-requests\"");
        string page = Shown(organiser.Html);
        page.ShouldContain($"My phone number is out of date ({tag}, late).");
        page.ShouldContain("Late: this was due on");
        page.ShouldContain($"Asked by {KettleAccounts.ModeratorEmail}");
        page.ShouldContain("This request is about you, so another organiser answers it.");
        organiser.Html.ShouldNotContain($"take-{own}");
        page.IndexOf($"({tag}, late)", StringComparison.Ordinal).ShouldBeLessThan(page.IndexOf($"spelt wrongly ({tag})", StringComparison.Ordinal), "soonest due first");

        (await organiser.PostAsync("/organiser/subject-requests", "take-" + late)).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/subject-requests?done=taken");
        (await db.ScalarAsync<string>("select state from identity.subject_request where id = @i", ("i", late))).ShouldBe("in_progress");
        await organiser.GetAsync("/organiser/subject-requests");
        (await organiser.PostAsync("/organiser/subject-requests", "complete-" + late, ("note", "Phone number updated."))).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/subject-requests?done=completed");
        await organiser.GetAsync("/organiser/subject-requests");
        (await organiser.PostAsync("/organiser/subject-requests", "reject-" + fresh, ("note", "Your display name is yours to change in the app."))).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/subject-requests?done=rejected");

        await organiser.GetAsync("/organiser/subject-requests?done=rejected");
        page = Shown(organiser.Html);
        page.ShouldContain("Answered. They've been told why");
        page.ShouldNotContain($"({tag}, late)");
        page.ShouldNotContain($"spelt wrongly ({tag})");
        await organiser.GetAsync("/organiser/subject-requests?all=true");
        page = Shown(organiser.Html);
        page.ShouldContain("Phone number updated.");
        page.ShouldContain("Not corrected");

        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage denied = await provider.GetAsync("/organiser/subject-requests");
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/access-denied");
    }

    [Fact]
    public async Task A_deletion_is_listed_with_its_day_and_what_holds_it()
    {
        RequireDatabase();
        Guid moderator = await db.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", KettleAccounts.ModeratorEmail));
        Guid id = await db.ScalarAsync<Guid>(
            """
            insert into identity.subject_request (id, tenant_id, subject_user_id, requested_by_user_id, kind, verified_at, due_at, held_for, created_at)
            values (gen_random_uuid(), @t, @s, @s, 'delete', now() - interval '20 days', now() - interval '6 days', array['household','safety'], now() - interval '20 days')
            returning id
            """, ("t", db.Data.TenantId), ("s", moderator));
        try
        {
            using Browser organiser = db.NewBrowser();
            await organiser.SignInAsync(KettleAccounts.OrganiserEmail);
            (await organiser.GetAsync("/organiser/subject-requests")).StatusCode.ShouldBe(HttpStatusCode.OK);
            organiser.Html.ShouldNotContain("[subject_requests.");
            string page = Shown(organiser.Html);
            page.ShouldContain("Deletion · Waiting");
            page.ShouldContain("Late: due on");
            page.ShouldContain("Someone else in a household they keep is enrolled or waiting for a place.");
            page.ShouldContain("A safety matter: an open report, a mute or suspension, or a restricted contact.");
            organiser.Html.ShouldNotContain($"take-{id}");
            organiser.Html.ShouldNotContain($"complete-{id}");
        }
        finally
        {
            await db.ScalarAsync<long>("with gone as (delete from identity.subject_request where id = @i returning 1) select count(*) from gone", ("i", id));
        }
    }
}

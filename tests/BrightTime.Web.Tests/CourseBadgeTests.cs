using System.Net;
using BrightTime.Modules.Learning.Badges;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.Modules.Workforce.Training;
using BrightTime.Seed;
using BrightTime.Seed.Kettle;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// County training badges (D135). A mentor completes a published course before it awards a badge.
/// The organiser makes the course's badge, a draft from the county's issuer whose criteria are the
/// course's units, changes its name, and starts it: the mentor, whose completion still counts, is
/// due it. The worker's award signs it as the county's, expiring after the completion's last day,
/// and a second award is nothing. The mentor sees it on their training page, anyone can check it,
/// and an organisation's mentor search shows it. A completion that has run out gets none. Stopped,
/// the badge is retired and the course awards nothing more; the mentor keeps theirs.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class CourseBadgeTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Uri Site = new("https://kettle.example.org/");

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task A_course_awards_the_countys_badge_to_those_who_complete_it()
    {
        RequireDatabase();
        SeedOrganisation org = db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal)
            .First(o => o.Status == "approved" && db.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org"));
        string suffix = YouthEnrolment.Letters();
        string email = $"badge-mentor-{suffix}@example.org";
        Guid mentor = SeedIds.For("user/" + email);
        await db.ScalarAsync<int>(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'mentor';
            insert into directory.org_membership (id, tenant_id, org_id, user_id, org_role, status, joined_at)
            values (gen_random_uuid(), @t, @o, @u, 'mentor', 'active', now());
            insert into workforce.mentor_profile (user_id, tenant_id, display_name, status, is_searchable, willing_virtual)
            values (@u, @t, @n, 'active', true, true);
            insert into directory.staff_clearance (id, tenant_id, user_id, org_id, clearance_kind, status, completed_on, expires_on)
            values (gen_random_uuid(), @t, @u, @o, 'background_check', 'cleared', current_date - 10, current_date + 300),
                   (gen_random_uuid(), @t, @u, @o, 'mandated_reporter_training', 'cleared', current_date - 10, current_date + 300);
            select 1;
            """,
            ("u", mentor), ("t", db.Data.TenantId), ("e", email), ("o", org.Id), ("n", $"Sky ({suffix})"));

        // A published course of two units, valid for twelve months, which the mentor completes.
        Guid organiserId = SeedIds.For("user/" + Organiser);
        Guid course;
        string title = "First aid " + suffix;
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, organiserId))
        {
            Training training = scope.ServiceProvider.GetRequiredService<Training>();
            course = (await training.SaveAsync(null, new CourseInput("first-aid-" + suffix, title, "Help until help comes.", "Kettle County", null, 2, 12,
                [new CourseUnitInput("Calling for help", "Ring 911.", null, 10), new CourseUnitInput("The recovery position", "Roll them over.", null, 20)]), Ct)).Value;
            (await training.PublishAsync(course, Ct)).IsSuccess.ShouldBeTrue();
        }

        await using (AsyncServiceScope scope = YouthEnrolment.As(db, mentor))
        {
            Training training = scope.ServiceProvider.GetRequiredService<Training>();
            CourseView view = (await training.GetAsync(course, Ct))!;
            foreach (CourseUnitView unit in view.Units)
            {
                (await training.CompleteUnitAsync(new UserId(mentor), course, unit.Id, Ct)).IsSuccess.ShouldBeTrue();
            }
        }

        // The organiser makes its badge, a draft from the county's issuer, and renames it.
        string editor = "/organiser/training/" + course;
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync(editor)).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("courses.badge.");
        (await organiser.PostAsync(editor, "badge-make")).Headers.Location!.PathAndQuery.ShouldBe($"{editor}?done=badge_made");
        Guid badge = await db.ScalarAsync<Guid>("select badge_class_id from workforce.course where id = @c", ("c", course));
        (await db.ScalarAsync<string>(
                "select c.status || '/' || (i.org_id is null)::text from learning.badge_class c join learning.issuer_profile i on i.id = c.issuer_id where c.id = @b",
                ("b", badge)))
            .ShouldBe("draft/true");
        (await db.ScalarAsync<string>("select criteria_md from learning.badge_class where id = @b", ("b", badge))).ShouldContain("2. The recovery position");

        await organiser.GetAsync(editor);
        string criteria = await db.ScalarAsync<string>("select criteria_md from learning.badge_class where id = @b", ("b", badge));
        (await organiser.PostAsync(editor, "badge-save", ("badge-name", "First aider " + suffix), ("badge-description", "Knows what to do until help comes."),
                ("badge-criteria", criteria)))
            .Headers.Location!.PathAndQuery.ShouldBe($"{editor}?done=badge_saved");

        // Started: the mentor, whose completion still counts, is due it.
        await organiser.GetAsync(editor);
        (await organiser.PostAsync(editor, "badge-start")).Headers.Location!.PathAndQuery.ShouldBe($"{editor}?done=badge_started");
        (await db.ScalarAsync<string>("select status from learning.badge_class where id = @b", ("b", badge))).ShouldBe("published");
        (await db.ScalarAsync<long>(
                "select count(*) from platform.outbox_message where message_type = 'workforce.training.badge_due' and payload::text like '%' || @u || '%'",
                ("u", mentor.ToString())))
            .ShouldBe(1);

        // The worker awards it, signed by the county, expiring after the completion's last day; twice is nothing.
        (Guid enrolment, DateOnly expires) = (await db.ScalarAsync<Guid>("select id from workforce.course_enrollment where course_id = @c and user_id = @u", ("c", course), ("u", mentor)),
            DateOnly.FromDateTime(await db.ScalarAsync<DateTime>("select expires_on::timestamp from workforce.course_enrollment where course_id = @c and user_id = @u", ("c", course), ("u", mentor))));
        CourseBadgeDue due = new(mentor, course, enrolment, badge, title, expires);
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, mentor))
        {
            Badges badges = scope.ServiceProvider.GetRequiredService<Badges>();
            (await badges.AwardForCourseAsync(due, Site, Ct)).ShouldNotBeNull();
            (await badges.AwardForCourseAsync(due, Site, Ct)).ShouldBeNull("they hold it already");
            (await badges.AwardForCourseAsync(due with { ExpiresOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2) }, Site, Ct))
                .ShouldBeNull("a completion that has run out gets none");
        }

        (await db.ScalarAsync<string>(
                """
                select (a.source_course_enrollment_id = @e)::text || '/' || (a.expires_on = ((@d::date + 1)::timestamp at time zone 'UTC'))::text || '/' || (a.credential_jwt is not null)::text
                from learning.badge_assertion a where a.badge_class_id = @b and a.recipient_user_id = @u
                """,
                ("e", enrolment), ("d", expires), ("b", badge), ("u", mentor)))
            .ShouldBe("true/true/true", "the test's scope keeps the county's time in UTC");
        string verify = await db.ScalarAsync<string>("select verify_slug from learning.badge_assertion where badge_class_id = @b and recipient_user_id = @u", ("b", badge), ("u", mentor));

        // The mentor sees it; anyone can check it; an organisation's mentor search shows it.
        using Browser mine = db.NewBrowser();
        await mine.SignInAsync(email);
        (await mine.GetAsync("/training")).StatusCode.ShouldBe(HttpStatusCode.OK);
        mine.Html.ShouldNotContain("training.badge");
        string trainingPage = Shown(mine.Html);
        trainingPage.ShouldContain("First aider " + suffix);
        trainingPage.ShouldContain("Valid");
        mine.Html.ShouldContain("/badges/" + verify);

        using Browser anyone = db.NewBrowser();
        (await anyone.GetAsync("/badges/" + verify)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(anyone.Html).ShouldContain("First aider " + suffix);

        using Browser staff = db.NewBrowser();
        await staff.SignInAsync($"staff@{org.Slug}.example.org");
        (await staff.GetAsync($"/provider/orgs/{org.Id}/mentors")).StatusCode.ShouldBe(HttpStatusCode.OK);
        string search = Shown(staff.Html);
        search.ShouldContain($"Sky ({suffix})");
        search.ShouldContain("County badges");
        search.ShouldContain("First aider " + suffix);

        // Stopped: retired, and the course awards nothing more; the mentor keeps theirs.
        await organiser.GetAsync(editor);
        (await organiser.PostAsync(editor, "badge-stop")).Headers.Location!.PathAndQuery.ShouldBe($"{editor}?done=badge_stopped");
        (await db.ScalarAsync<string>("select status from learning.badge_class where id = @b", ("b", badge))).ShouldBe("retired");
        (await db.ScalarAsync<long>("select count(*) from workforce.course where id = @c and badge_class_id is null", ("c", course))).ShouldBe(1);
        (await db.ScalarAsync<long>("select count(*) from learning.badge_assertion where badge_class_id = @b and revoked_at is null", ("b", badge))).ShouldBe(1);
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, organiserId))
        {
            (await scope.ServiceProvider.GetRequiredService<Training>().AwardBadgeToHoldersAsync(course, Ct)).Error!.Code.ShouldBe("training.no_badge");
        }
    }
}

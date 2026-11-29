using System.Globalization;
using System.Net;
using BrightTime.Modules.Workforce.Gigs;
using BrightTime.Seed;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// Hours (D133). A mentor on an active assignment logs hours on its gig's page; a second entry for
/// the same day and activity, a day before the start or in the future, and more than 16 hours on
/// a day are refused. The organisation's staff see them waiting, reject one with a reason (the
/// mentor is told and sees why), and the mentor changes it, which sends it again; staff approve
/// all, and both sides see the totals. Approved hours are fixed. No one decides on their own
/// hours. A suspended assignment takes no hours but its waiting ones can be withdrawn. Someone
/// outside the organisation, and the mentor, don't reach its hours page.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class GigHoursTests(ConsoleFixture db)
{
    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    /// <summary>Today in the county's time, as the pages judge days.</summary>
    private static DateOnly Today => SystemClock.Instance.TodayIn(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));

    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public void Hours_are_open_from_the_start_to_today_and_for_two_weeks_after_the_end()
    {
        DateOnly today = new(2026, 11, 28);
        HoursLog.Window("active", new DateOnly(2026, 11, 1), null, today, out string? closed).ShouldBe((new DateOnly(2026, 11, 1), today));
        closed.ShouldBeNull();
        HoursLog.Window("active", new DateOnly(2026, 1, 1), null, today, out _).ShouldBe((today.AddDays(-60), today), "at most 60 days back");
        HoursLog.Window("active", today.AddDays(3), null, today, out closed).ShouldBeNull();
        closed.ShouldBe(HoursLog.ClosedNotStarted);
        HoursLog.Window("suspended", new DateOnly(2026, 11, 1), null, today, out closed).ShouldBeNull();
        closed.ShouldBe(HoursLog.ClosedSuspended);
        HoursLog.Window("completed", new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 20), today, out _)
            .ShouldBe((new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 20)), "up to its last day, in the grace");
        HoursLog.Window("ended_early", new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 13), today, out closed).ShouldBeNull("15 days after");
        closed.ShouldBe(HoursLog.ClosedEnded);
    }

    [Fact]
    public async Task A_mentor_logs_hours_and_the_organisation_rejects_then_approves_them()
    {
        RequireDatabase();
        List<SeedOrganisation> providers = [.. db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal)
            .Where(o => o.Status == "approved" && db.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org")).Take(2)];
        SeedOrganisation org = providers[0];
        SeedOrganisation other = providers[1];
        string suffix = YouthEnrolment.Letters();
        string email = $"hours-mentor-{suffix}@example.org";
        Guid mentor = SeedIds.For("user/" + email);
        Guid gig = UuidV7.NewId();
        Guid assignment = UuidV7.NewId();
        string title = "Reading buddy " + suffix;
        DateOnly started = Today.AddDays(-5);

        await db.ScalarAsync<int>(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'mentor';
            insert into directory.org_membership (id, tenant_id, org_id, user_id, org_role, status, joined_at)
            values (gen_random_uuid(), @t, @home, @u, 'mentor', 'active', now());
            insert into workforce.mentor_profile (user_id, tenant_id, display_name, status, is_searchable)
            values (@u, @t, @n, 'active', true);
            insert into workforce.gig (id, tenant_id, org_id, title, description, compensation_kind, openings, filled_count, status, is_virtual)
            values (@g, @t, @o, @title, 'Read with young people.', 'volunteer', 1, 1, 'filled', true);
            insert into workforce.gig_application (id, tenant_id, gig_id, mentor_user_id, state, applied_at, decided_at)
            values (@app, @t, @g, @u, 'accepted', now(), now());
            insert into workforce.gig_assignment (id, tenant_id, gig_id, mentor_user_id, org_id, application_id, started_on, status, clearance_verified_at, training_verified_at)
            values (@a, @t, @g, @u, @o, @app, @s, 'active', now(), now());
            select 1;
            """,
            ("u", mentor), ("t", db.Data.TenantId), ("e", email), ("n", $"Ash ({suffix})"), ("g", gig), ("o", org.Id), ("title", title), ("a", assignment), ("s", started),
            ("app", UuidV7.NewId()), ("home", other.Id));

        // The mentor logs two and a half hours today; the same day and activity again, a day before the start, and too long a day are refused.
        string gigPage = "/gigs/" + gig;
        using Browser mine = db.NewBrowser();
        await mine.SignInAsync(email);
        (await mine.GetAsync(gigPage)).StatusCode.ShouldBe(HttpStatusCode.OK);
        mine.Html.ShouldNotContain("hours.");
        Shown(mine.Html).ShouldContain("No hours logged yet.");
        (await mine.PostAsync(gigPage, "log", ("log-day", Iso(Today)), ("log-hours", "2.5"), ("log-activity", "Reading"), ("log-note", "Two groups.")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{gigPage}?done=hours_logged");
        Guid first = await db.ScalarAsync<Guid>("select id from workforce.hours_log where assignment_id = @a", ("a", assignment));
        (await db.ScalarAsync<string>("select minutes || '/' || activity from workforce.hours_log where id = @id", ("id", first))).ShouldBe("150/Reading");

        await mine.GetAsync(gigPage);
        (await mine.PostAsync(gigPage, "log", ("log-day", Iso(Today)), ("log-hours", "1"), ("log-activity", "Reading"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(mine.Html).ShouldContain("There's an entry for that day and activity already");
        (await mine.PostAsync(gigPage, "log", ("log-day", Iso(started.AddDays(-1))), ("log-hours", "1"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(mine.Html).ShouldContain("Choose a day from the assignment's start to today");
        (await mine.PostAsync(gigPage, "log", ("log-day", Iso(Today)), ("log-hours", "14"), ("log-activity", "Marking"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(mine.Html).ShouldContain("No more than 16 hours on one day");

        // Staff see it waiting and reject it with a reason; the mentor is told.
        string hoursPage = $"/provider/orgs/{org.Id}/hours";
        using Browser staff = db.NewBrowser();
        await staff.SignInAsync($"staff@{org.Slug}.example.org");
        (await staff.GetAsync(hoursPage)).StatusCode.ShouldBe(HttpStatusCode.OK);
        staff.Html.ShouldNotContain("provider.hours.");
        string waiting = Shown(staff.Html);
        waiting.ShouldContain($"Ash ({suffix})");
        waiting.ShouldContain("2.5 h");
        waiting.ShouldContain("Two groups.");
        (await staff.PostAsync(hoursPage, "reject-" + first, ("reason", "That was yesterday, wasn't it?")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{hoursPage}?done=rejected");
        (await db.ScalarAsync<long>(
                "select count(*) from platform.outbox_message where message_type = 'platform.notification.requested' and payload::text like '%' || @key || '%'",
                ("key", "hours_log.rejected:" + first.ToString("N"))))
            .ShouldBe(1);
        (await db.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'workforce.hours.rejected' and @id = any(subject_ids)", ("id", first)))
            .ShouldBe(1);

        // The mentor sees why, moves it to yesterday, which sends it again; and logs another day.
        await mine.GetAsync(gigPage);
        string rejected = Shown(mine.Html);
        rejected.ShouldContain("Rejected because:");
        rejected.ShouldContain("That was yesterday, wasn't it?");
        (await mine.PostAsync(gigPage, "edit-" + first, ($"edit-{first}-day", Iso(Today.AddDays(-1))), ($"edit-{first}-hours", "2.5"),
                ($"edit-{first}-activity", "Reading"), ($"edit-{first}-note", "Two groups.")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{gigPage}?done=hours_saved");
        (await db.ScalarAsync<string>("select worked_on::text || '/' || (rejected_at is null)::text || '/' || (rejected_reason is null)::text from workforce.hours_log where id = @id", ("id", first)))
            .ShouldBe(Iso(Today.AddDays(-1)) + "/true/true");
        await mine.GetAsync(gigPage);
        (await mine.PostAsync(gigPage, "log", ("log-day", Iso(Today.AddDays(-2))), ("log-hours", "1")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{gigPage}?done=hours_logged");

        // No one decides on their own hours.
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, mentor))
        {
            Result own = await scope.ServiceProvider.GetRequiredService<HoursLog>().ApproveAsync(new OrganisationId(org.Id), first, new UserId(mentor), TestContext.Current.CancellationToken);
            own.Error!.Code.ShouldBe("hours.own");
        }

        // Staff approve both at once; both sides see the total, and approved hours are fixed.
        await staff.GetAsync(hoursPage);
        Shown(staff.Html).ShouldContain("Approve all 2");
        (await staff.PostAsync(hoursPage, "approve-all-" + assignment))
            .Headers.Location!.PathAndQuery.ShouldBe($"{hoursPage}?done=approved_all");
        (await db.ScalarAsync<long>("select count(*) from workforce.hours_log where assignment_id = @a and approved_at is not null", ("a", assignment))).ShouldBe(2);
        await staff.GetAsync(hoursPage);
        Shown(staff.Html).ShouldNotContain($"Ash ({suffix})");
        (await staff.GetAsync($"{hoursPage}?assignment={assignment}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(staff.Html).ShouldContain("Hours approved: 3.5 h");
        await staff.GetAsync($"/provider/orgs/{org.Id}/gigs/{gig}");
        Shown(staff.Html).ShouldContain("Hours approved: 3.5 h");

        await mine.GetAsync("/gigs");
        Shown(mine.Html).ShouldContain("Hours approved on all your assignments: 3.5 h");
        await mine.GetAsync(gigPage);
        mine.Html.ShouldNotContain("withdraw-" + first);
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, mentor))
        {
            Result fixedHours = await scope.ServiceProvider.GetRequiredService<HoursLog>()
                .EditAsync(new UserId(mentor), first, new HoursInput(Today, 60, "Reading", null), TestContext.Current.CancellationToken);
            fixedHours.Error!.Code.ShouldBe("hours.approved");
        }

        // Suspended, it takes no hours; a waiting entry can still be withdrawn.
        await mine.PostAsync(gigPage, "log", ("log-day", Iso(Today)), ("log-hours", "0.75"), ("log-activity", "Planning"));
        Guid planning = await db.ScalarAsync<Guid>("select id from workforce.hours_log where assignment_id = @a and activity = 'Planning'", ("a", assignment));
        await db.ScalarAsync<int>(
            "update workforce.gig_assignment set status = 'suspended', suspended_at = now(), suspended_for = '{clearance}' where id = @a; select 1;", ("a", assignment));
        await mine.GetAsync(gigPage);
        string suspended = Shown(mine.Html);
        suspended.ShouldContain("Hours can't be logged while the assignment is suspended.");
        mine.Html.ShouldNotContain("name=\"log-day\"");
        (await mine.PostAsync(gigPage, "withdraw-" + planning)).Headers.Location!.PathAndQuery.ShouldBe($"{gigPage}?done=hours_withdrawn");
        (await db.ScalarAsync<long>("select count(*) from workforce.hours_log where id = @id", ("id", planning))).ShouldBe(0);

        // Someone outside the organisation, and the mentor, don't reach its hours.
        using Browser outsider = db.NewBrowser();
        await outsider.SignInAsync($"staff@{other.Slug}.example.org");
        (await outsider.GetAsync(hoursPage)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await mine.GetAsync(hoursPage)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}

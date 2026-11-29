using System.Net;
using BrightTime.Modules.Workforce.Gigs;
using BrightTime.Seed;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.Web.Tests;

/// <summary>
/// Assignments (D132, M6's acceptance test). The schema refuses an active assignment without both
/// verification times. A mentor's accepted offer waits; the organisation's staff can't start it
/// while the mentor isn't cleared for the organisation (their own organisation's record doesn't
/// count) or hasn't done the gig's course; once both hold it starts, stamped. A clearance that runs
/// out overnight is caught by the nightly sweep with nobody acting: the assignment is suspended for
/// it, audited, and the mentor and the organisation's admins are told; both sides see why. It
/// doesn't resume until the clearance is current again; ended early, it gives the opening back.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class GigAssignmentsTests(ConsoleFixture db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    /// <summary>Today in the county's time, as the pages judge days.</summary>
    private static string Today => SystemClock.Instance.TodayIn(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"))
        .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public void The_sweep_runs_at_a_quarter_past_midnight_in_the_county()
    {
        TimeZoneInfo york = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        AssignmentSweepHandler.NextRun(new DateTimeOffset(2026, 11, 28, 3, 0, 0, TimeSpan.Zero), york)
            .ShouldBe(new DateTimeOffset(2026, 11, 28, 5, 15, 0, TimeSpan.Zero), "10 p.m. the night before: tonight's");
        AssignmentSweepHandler.NextRun(new DateTimeOffset(2026, 11, 28, 5, 20, 0, TimeSpan.Zero), york)
            .ShouldBe(new DateTimeOffset(2026, 11, 29, 5, 15, 0, TimeSpan.Zero), "just after it ran: tomorrow night's");
        AssignmentSweepHandler.NextRun(new DateTimeOffset(2026, 7, 1, 3, 0, 0, TimeSpan.Zero), york)
            .ShouldBe(new DateTimeOffset(2026, 7, 1, 4, 15, 0, TimeSpan.Zero), "in summer time");
    }

    [Fact]
    public async Task An_assignment_starts_behind_both_gates_and_is_suspended_overnight_when_a_clearance_lapses()
    {
        RequireDatabase();
        List<SeedOrganisation> providers = [.. db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal)
            .Where(o => o.Status == "approved" && db.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org")
                && db.Data.Users.Any(u => u.Email == $"admin@{o.Slug}.example.org")).Take(2)];
        SeedOrganisation posting = providers[0];
        SeedOrganisation home = providers[1];
        string suffix = YouthEnrolment.Letters();
        string email = $"assign-mentor-{suffix}@example.org";
        Guid mentor = SeedIds.For("user/" + email);
        Guid gig = UuidV7.NewId();
        Guid course = UuidV7.NewId();
        Guid application = UuidV7.NewId();
        string title = "Robotics coach " + suffix;

        // A filled gig needing one course, and the mentor's accepted offer; cleared by their own organisation only.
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
            insert into workforce.course (id, tenant_id, slug, title, status, published_at) values (@c, @t, @slug, @ctitle, 'published', now());
            insert into workforce.gig (id, tenant_id, org_id, title, description, compensation_kind, openings, filled_count, required_course_ids, status, is_virtual)
            values (@g, @t, @o, @title, 'Coach the robotics club.', 'volunteer', 1, 1, array[@c], 'filled', true);
            insert into workforce.gig_application (id, tenant_id, gig_id, mentor_user_id, state, applied_at, decided_at)
            values (@a, @t, @g, @u, 'accepted', now(), now());
            insert into directory.staff_clearance (id, tenant_id, user_id, org_id, clearance_kind, status, completed_on, expires_on)
            values (gen_random_uuid(), @t, @u, @home, 'background_check', 'cleared', current_date - 10, current_date + 300),
                   (gen_random_uuid(), @t, @u, @home, 'mandated_reporter_training', 'cleared', current_date - 10, current_date + 300);
            select 1;
            """,
            ("u", mentor), ("t", db.Data.TenantId), ("e", email), ("home", home.Id), ("n", $"Sam ({suffix})"), ("c", course), ("slug", "robot-safety-" + suffix),
            ("ctitle", "Robot safety " + suffix), ("g", gig), ("o", posting.Id), ("title", title), ("a", application));

        // The schema's own gate: no active assignment without both verification times.
        PostgresException refused = await Should.ThrowAsync<PostgresException>(() => db.ScalarAsync<int>(
            """
            insert into workforce.gig_assignment (id, tenant_id, gig_id, mentor_user_id, org_id, application_id, started_on, status, clearance_verified_at)
            values (gen_random_uuid(), @t, @g, @u, @o, @a, current_date, 'active', now());
            select 1;
            """, ("t", db.Data.TenantId), ("g", gig), ("u", mentor), ("o", posting.Id), ("a", application)));
        refused.ConstraintName.ShouldBe("ck_gig_assignment_gates");

        // Staff see the offer waiting, flagged, and can't start it: not cleared here.
        string page = $"/provider/orgs/{posting.Id}/gigs/{gig}";
        using Browser staff = db.NewBrowser();
        await staff.SignInAsync($"staff@{posting.Slug}.example.org");
        (await staff.GetAsync(page)).StatusCode.ShouldBe(HttpStatusCode.OK);
        staff.Html.ShouldNotContain("provider.gigs.");
        string waiting = Shown(staff.Html);
        waiting.ShouldContain("Accepted, waiting to start");
        waiting.ShouldContain("Not cleared for this organisation yet");
        waiting.ShouldContain("Training still to do: Robot safety " + suffix);
        string start = "start-" + application;
        (await staff.PostAsync(page, start, ("starts", Today)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(staff.Html).ShouldContain("isn't cleared for this organisation");

        // Cleared by the posting organisation, still not trained; then trained: it starts.
        await db.ScalarAsync<int>(
            """
            insert into directory.staff_clearance (id, tenant_id, user_id, org_id, clearance_kind, status, completed_on, expires_on)
            values (gen_random_uuid(), @t, @u, @o, 'background_check', 'cleared', current_date - 10, current_date + 300),
                   (gen_random_uuid(), @t, @u, @o, 'mandated_reporter_training', 'cleared', current_date - 10, current_date + 300);
            select 1;
            """, ("t", db.Data.TenantId), ("u", mentor), ("o", posting.Id));
        await staff.GetAsync(page);
        (await staff.PostAsync(page, start, ("starts", Today)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(staff.Html).ShouldContain("hasn't done the training required");
        await db.ScalarAsync<int>(
            "insert into workforce.course_enrollment (id, tenant_id, course_id, user_id, started_at, completed_at) values (gen_random_uuid(), @t, @c, @u, now(), now()); select 1;",
            ("t", db.Data.TenantId), ("c", course), ("u", mentor));
        await staff.GetAsync(page);
        Shown(staff.Html).ShouldContain("Cleared and trained: ready to start.");
        (await staff.PostAsync(page, start, ("starts", Today)))
            .Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=started");
        Guid assignment = await db.ScalarAsync<Guid>("select id from workforce.gig_assignment where application_id = @a", ("a", application));
        (await db.ScalarAsync<string>(
                "select status || '/' || (clearance_verified_at is not null)::text || '/' || (training_verified_at is not null)::text from workforce.gig_assignment where id = @id",
                ("id", assignment)))
            .ShouldBe("active/true/true");

        using Browser mine = db.NewBrowser();
        await mine.SignInAsync(email);
        (await mine.GetAsync("/gigs/" + gig)).StatusCode.ShouldBe(HttpStatusCode.OK);
        mine.Html.ShouldNotContain("gigs.");
        Shown(mine.Html).ShouldContain("On the gig");

        // Overnight, the posting organisation's background check runs out; the sweep catches it with nobody acting.
        await db.ScalarAsync<int>(
            "update directory.staff_clearance set expires_on = current_date - 2, completed_on = current_date - 400 where user_id = @u and org_id = @o and clearance_kind = 'background_check'; select 1;",
            ("u", mentor), ("o", posting.Id));
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, mentor))
        {
            AssignmentSweepHandler sweep = ActivatorUtilities.CreateInstance<AssignmentSweepHandler>(scope.ServiceProvider);
            (await sweep.SweepAsync(bookNext: false, Ct)).ShouldBeGreaterThanOrEqualTo(1);
        }

        (await db.ScalarAsync<string>("select status || '/' || array_to_string(suspended_for, ',') from workforce.gig_assignment where id = @id", ("id", assignment)))
            .ShouldBe("suspended/clearance");
        (await db.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'workforce.gig_assignment.suspended' and @id = any(subject_ids)", ("id", assignment)))
            .ShouldBe(1);
        (await db.ScalarAsync<long>(
                "select count(*) from platform.outbox_message where message_type = 'platform.notification.requested' and payload::text like '%' || @key || '%'",
                ("key", "gig_assignment.suspended:" + assignment.ToString("N"))))
            .ShouldBeGreaterThanOrEqualTo(2, "the mentor, and the organisation's owners and admins");

        await mine.GetAsync("/gigs");
        string board = Shown(mine.Html);
        board.ShouldContain("Suspended");
        board.ShouldContain("A clearance the county requires isn't current for this organisation.");
        board.ShouldContain("You're off this gig until it's put right.");

        // It doesn't resume while the clearance is out; renewed, it does, and is stamped afresh.
        string resume = "resume-" + assignment;
        await staff.GetAsync(page);
        Shown(staff.Html).ShouldContain("Suspended");
        (await staff.PostAsync(page, resume)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(staff.Html).ShouldContain("isn't cleared for this organisation");
        await db.ScalarAsync<int>(
            "update directory.staff_clearance set expires_on = current_date + 365, completed_on = current_date - 1 where user_id = @u and org_id = @o and clearance_kind = 'background_check'; select 1;",
            ("u", mentor), ("o", posting.Id));
        await staff.GetAsync(page);
        (await staff.PostAsync(page, resume)).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=resumed");
        (await db.ScalarAsync<string>("select status || '/' || cardinality(suspended_for) from workforce.gig_assignment where id = @id", ("id", assignment)))
            .ShouldBe("active/0");

        // Ended early: the opening is free, and the filled gig waits paused.
        await staff.GetAsync(page);
        (await staff.PostAsync(page, "end-" + assignment, ("ended", Today),
                ("note", "Moved away."), ("outcome", "ended_early")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=ended_early");
        (await db.ScalarAsync<string>("select status || '/' || coalesce(end_note, '') from workforce.gig_assignment where id = @id", ("id", assignment)))
            .ShouldBe("ended_early/Moved away.");
        (await db.ScalarAsync<string>("select status || '/' || filled_count from workforce.gig where id = @g", ("g", gig))).ShouldBe("paused/0");

        // Someone outside the organisation doesn't see its assignments.
        using Browser outsider = db.NewBrowser();
        await outsider.SignInAsync($"staff@{home.Slug}.example.org");
        (await outsider.GetAsync(page)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}

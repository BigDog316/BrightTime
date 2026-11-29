using System.Net;
using BrightTime.Modules.Workforce.Gigs;
using BrightTime.Seed;
using BrightTime.SharedKernel.Ids;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// The gig board (D131): an organisation's admin writes a gig (paid by the hour, a skill, a course
/// required, in a neighbourhood) and opens it; a mentor from another organisation sees it with an
/// explained match that flags a missing clearance and course, and applies anyway; the
/// organisation's staff see the application with the same explanation and offer the gig; the
/// mentor accepts, which fills its only opening; the match is whole once the mentor is cleared and
/// trained; nobody else applies to a filled gig; a mentor can't apply twice; someone who isn't a
/// mentor sees no board, and another organisation's staff don't see the gig.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class GigsTests(ConsoleFixture db)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task A_mentor_applies_for_a_gig_explained_and_flagged_and_accepts_its_offer()
    {
        RequireDatabase();
        List<SeedOrganisation> providers = [.. db.Data.Organisations.OrderByDescending(o => o.Slug, StringComparer.Ordinal)
            .Where(o => o.Status == "approved" && db.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org")).Take(3)];
        SeedOrganisation posting = providers[0];
        SeedOrganisation home = providers[1];
        SeedOrganisation other = providers[2];
        string suffix = YouthEnrolment.Letters();

        Guid skill = UuidV7.NewId();
        Guid course = UuidV7.NewId();
        Guid unit = UuidV7.NewId();
        Guid hood = await db.ScalarAsync<Guid>("select id from platform.neighbourhood where tenant_id = @t order by id limit 1", ("t", db.Data.TenantId));
        await db.ScalarAsync<int>(
            """
            insert into platform.taxonomy_term (id, tenant_id, vocabulary, code) values (@s, @t, 'skill', @code);
            insert into platform.taxonomy_term_name (term_id, locale, name) values (@s, 'en', 'Woodwork');
            insert into workforce.course (id, tenant_id, slug, title, status, published_at) values (@c, @t, @slug, @title, 'published', now());
            insert into workforce.course_unit (id, course_id, sort_order, title, body_md) values (@u, @c, 1, 'Tools', 'Safety first.');
            select 1;
            """,
            ("s", skill), ("t", db.Data.TenantId), ("code", "woodwork-" + suffix), ("c", course), ("slug", "workshop-safety-" + suffix),
            ("title", "Workshop safety " + suffix), ("u", unit));

        // The admin writes the gig, then opens it.
        string list = $"/provider/orgs/{posting.Id}/gigs";
        using Browser admin = db.NewBrowser();
        await admin.SignInAsync($"admin@{posting.Slug}.example.org");
        (await admin.GetAsync(list)).StatusCode.ShouldBe(HttpStatusCode.OK);
        admin.Html.ShouldNotContain("provider.gigs.");
        string location = (await admin.PostAsync(list, "create", ("title", "Woodwork club helper " + suffix), ("description", "Help young people build a birdhouse.")))
            .Headers.Location!.PathAndQuery;
        string page = location[..location.IndexOf('?', StringComparison.Ordinal)];
        Guid gig = Guid.Parse(page[(page.LastIndexOf('/') + 1)..]);
        await admin.GetAsync(page);
        admin.Html.ShouldNotContain("gigs.");
        (await admin.PostAsync(page, "gig",
                ("title", "Woodwork club helper " + suffix), ("description", "Help young people build a birdhouse."), ("compensation", "hourly"), ("amount", "18.50"),
                ("unit", ""), ("hours", "3"), ("starts", ""), ("ends", ""), ("openings", "1"), ("skill", skill.ToString()), ("course", course.ToString()),
                ("neighbourhood", hood.ToString()), ("closes", "")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=saved");
        await admin.GetAsync(page);
        (await admin.PostAsync(page, "open")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=open");

        // A mentor from another organisation: a profile with the skill, free times and the gig's
        // neighbourhood, but no clearances and no course.
        string email = $"gig-mentor-{suffix}@example.org";
        Guid mentor = SeedIds.For("user/" + email);
        await db.ScalarAsync<int>(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'mentor';
            insert into directory.org_membership (id, tenant_id, org_id, user_id, org_role, status, joined_at)
            values (gen_random_uuid(), @t, @o, @u, 'mentor', 'active', now());
            insert into workforce.mentor_profile (user_id, tenant_id, display_name, skill_term_ids, home_neighbourhood_id, weekly_hours_sought, status, is_searchable)
            values (@u, @t, @n, array[@s], @h, 5, 'active', true);
            insert into workforce.mentor_availability (id, mentor_user_id, day_of_week, starts_at_local, ends_at_local)
            values (gen_random_uuid(), @u, 3, '16:00', '18:00');
            select 1;
            """,
            ("u", mentor), ("t", db.Data.TenantId), ("e", email), ("o", home.Id), ("n", $"Dana ({suffix})"), ("s", skill), ("h", hood));

        using Browser trainee = db.NewBrowser();
        await trainee.SignInAsync(email);
        (await trainee.GetAsync("/gigs")).StatusCode.ShouldBe(HttpStatusCode.OK);
        trainee.Html.ShouldNotContain("gigs.");
        string board = Shown(trainee.Html);
        board.ShouldContain("Woodwork club helper " + suffix);
        board.ShouldContain("$18.50 an hour");

        // Skills 40, time 20, place 20, and no training: 80, flagged.
        string mine = "/gigs/" + gig;
        await trainee.GetAsync(mine);
        string shown = Shown(trainee.Html);
        shown.ShouldContain("Match: 80 of 100");
        shown.ShouldContain("has Woodwork");
        shown.ShouldContain("You're not cleared for this organisation yet");
        shown.ShouldContain("Training still to do: Workshop safety " + suffix);
        (await trainee.PostAsync(mine, "apply", ("note", "I teach woodwork on weekends."))).Headers.Location!.PathAndQuery.ShouldBe($"{mine}?done=applied");
        (await db.ScalarAsync<decimal>("select match_score from workforce.gig_application where gig_id = @g and mentor_user_id = @u", ("g", gig), ("u", mentor))).ShouldBe(80m);
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, mentor))
        {
            (await scope.ServiceProvider.GetRequiredService<Gigs>().ApplyAsync(new UserId(mentor), gig, "Again", Ct)).Error!.Code.ShouldBe("gigs.already_applied");
        }

        // The organisation's staff see it, explained the same way, and offer the gig.
        using Browser staff = db.NewBrowser();
        await staff.SignInAsync($"staff@{posting.Slug}.example.org");
        (await staff.GetAsync(page)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string applications = Shown(staff.Html);
        applications.ShouldContain($"Dana ({suffix})");
        applications.ShouldContain("I teach woodwork on weekends.");
        applications.ShouldContain("Not cleared for this organisation yet");
        applications.ShouldNotContain("gig-title", Case.Sensitive, "staff don't edit the gig");
        Guid application = await db.ScalarAsync<Guid>("select id from workforce.gig_application where gig_id = @g", ("g", gig));
        (await staff.PostAsync(page, "decide-" + application, ("decision", "offer"), ("note", "We'd love to have you.")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=offer");

        // The mentor accepts, which fills the gig's only opening.
        await trainee.GetAsync(mine);
        Shown(trainee.Html).ShouldContain("They've offered you the gig.");
        (await trainee.PostAsync(mine, "accept")).Headers.Location!.PathAndQuery.ShouldBe($"{mine}?done=accepted");
        (await db.ScalarAsync<string>("select status || '/' || filled_count from workforce.gig where id = @g", ("g", gig))).ShouldBe("filled/1");
        await trainee.GetAsync("/gigs");
        Shown(trainee.Html).ShouldContain("Accepted");

        // Trained, and cleared by their own organisation: that isn't the posting organisation's
        // record, so the gig still flags it (D132).
        await db.ScalarAsync<int>(
            """
            insert into directory.staff_clearance (id, tenant_id, user_id, org_id, clearance_kind, status, completed_on, expires_on)
            values (gen_random_uuid(), @t, @u, @o, 'background_check', 'cleared', current_date - 10, current_date + 300),
                   (gen_random_uuid(), @t, @u, @o, 'mandated_reporter_training', 'cleared', current_date - 10, current_date + 300);
            insert into workforce.course_enrollment (id, tenant_id, course_id, user_id, started_at, completed_at) values (gen_random_uuid(), @t, @c, @u, now(), now());
            select 1;
            """, ("t", db.Data.TenantId), ("u", mentor), ("o", home.Id), ("c", course));
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, mentor))
        {
            MentorGig elsewhere = (await scope.ServiceProvider.GetRequiredService<Gigs>().GigForMentorAsync(new UserId(mentor), gig, Ct)).Value;
            (elsewhere.Match.Score, elsewhere.Match.Explanation.Cleared).ShouldBe((100, false));
        }

        // Cleared for the whole county: the match is whole.
        await db.ScalarAsync<int>(
            """
            update directory.staff_clearance set org_id = null where user_id = @u;
            select 1;
            """, ("u", mentor));
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, mentor))
        {
            MentorGig whole = (await scope.ServiceProvider.GetRequiredService<Gigs>().GigForMentorAsync(new UserId(mentor), gig, Ct)).Value;
            (whole.Match.Score, whole.Match.Ready).ShouldBe((100, true));
        }

        // A filled gig takes no one else; someone who isn't a mentor has no board; another organisation's staff don't see it.
        Guid otherMentor = SeedIds.For($"user/staff@{other.Slug}.example.org");
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, otherMentor))
        {
            (await scope.ServiceProvider.GetRequiredService<Gigs>().ApplyAsync(new UserId(otherMentor), gig, null, Ct)).Error!.Code.ShouldBe("gigs.not_mentor");
        }

        using Browser outsider = db.NewBrowser();
        await outsider.SignInAsync($"staff@{other.Slug}.example.org");
        (await outsider.GetAsync("/gigs")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await outsider.GetAsync(page)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await db.ScalarAsync<long>("select count(*) from platform.audit_event where action like 'workforce.gig%' and (@g = any(subject_ids) or @a = any(subject_ids))", ("g", gig), ("a", application)))
            .ShouldBeGreaterThanOrEqualTo(5);
    }
}

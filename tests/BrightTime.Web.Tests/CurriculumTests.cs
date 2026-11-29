using System.Net;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.Modules.Workforce.Curriculum;
using BrightTime.Seed;
using BrightTime.Seed.Kettle;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// The curriculum library (D134). An organisation's admin writes a curriculum session by session,
/// with links (one that isn't https refused, what was typed kept), and submits it; it's fixed while
/// it waits. The county's organiser asks for changes with a note (none refused), the admin changes
/// it and submits again, and the organiser vets it into the library. Another organisation's staff
/// read it there and adopt it for a published listing, whose public page then names it; adopting
/// it twice is refused. Archived, it leaves the library and the listing. Programme staff don't
/// write curricula; a young person doesn't read the library.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class CurriculumTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task An_organisation_writes_a_curriculum_the_county_vets_it_and_another_adopts_it()
    {
        RequireDatabase();
        List<SeedOrganisation> providers = [.. db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal)
            .Where(o => o.Status == "approved" && db.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org") && db.Data.Users.Any(u => u.Email == $"admin@{o.Slug}.example.org")
                && db.Data.Listings.Any(l => l.OrgId == o.Id && l.Status == "published"))
            .Take(2)];
        SeedOrganisation author = providers[0];
        SeedOrganisation adopter = providers[1];
        string suffix = YouthEnrolment.Letters();
        string slug = "garden-science-" + suffix;
        string title = "Garden science " + suffix;

        // The author's admin begins one.
        string listPage = $"/provider/orgs/{author.Id}/curriculum";
        using Browser admin = db.NewBrowser();
        await admin.SignInAsync($"admin@{author.Slug}.example.org");
        (await admin.GetAsync(listPage)).StatusCode.ShouldBe(HttpStatusCode.OK);
        admin.Html.ShouldNotContain("provider.curriculum.");
        HttpResponseMessage made = await admin.PostAsync(listPage, "create", ("title", title), ("slug", slug));
        Guid id = await db.ScalarAsync<Guid>("select id from workforce.curriculum where slug = @s", ("s", slug));
        string page = $"{listPage}/{id}";
        made.Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=created");

        // Two sessions and a link that isn't https: refused, and the page keeps what was typed.
        (await admin.GetAsync(page)).StatusCode.ShouldBe(HttpStatusCode.OK);
        admin.Html.ShouldNotContain("curriculum.");
        (string, string)[] fields =
        [
            ("title", title), ("slug", slug), ("summary", "Young people grow seeds and measure them."), ("age-min", "10"), ("age-max", "14"),
            ("licence", "cc-by-sa-4.0"),
            ("session-title-0", "Seeds"), ("session-objectives-0", "Know what a seed needs."), ("session-plan-0", "Plant cress; **water** it."), ("session-minutes-0", "60"),
            ("session-title-1", "Measuring"), ("session-plan-1", "Measure and chart."), ("session-minutes-1", "90"),
            ("resource-label-0", "Seed guide"), ("resource-link-0", "http://example.org/seeds.pdf"), ("resource-kind-0", "handout"), ("resource-session-0", ""),
        ];
        (await admin.PostAsync(page, "curriculum-save", fields)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string refused = Shown(admin.Html);
        refused.ShouldContain("Each resource is a link that starts with https://.");
        refused.ShouldContain("Measure and chart.");
        (await db.ScalarAsync<int>("select session_count::int from workforce.curriculum where id = @id", ("id", id))).ShouldBe(0);

        fields[^3] = ("resource-link-0", "https://example.org/seeds.pdf");
        fields[^3].Item1.ShouldBe("resource-link-0");
        (await admin.PostAsync(page, "curriculum-save", fields)).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=saved");
        (await db.ScalarAsync<string>("select session_count || '/' || total_hours || '/' || licence from workforce.curriculum where id = @id", ("id", id)))
            .ShouldBe("2/2.50/cc-by-sa-4.0");

        // A second resource for the second session. The form carries every row, so later saves keep it.
        fields = [.. fields, ("resource-label-1", "Chart template"), ("resource-link-1", "https://example.org/chart"), ("resource-kind-1", "worksheet"), ("resource-session-1", "2")];
        await admin.GetAsync(page);
        (await admin.PostAsync(page, "curriculum-save", fields)).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=saved");
        (await db.ScalarAsync<string>(
                """
                select s.title from workforce.curriculum_resource r join workforce.curriculum_session s on s.id = r.session_id
                where r.curriculum_id = @id and r.label = 'Chart template'
                """, ("id", id)))
            .ShouldBe("Measuring");

        // Submitted, it's fixed while it waits, and the county's organiser is told (D136).
        await admin.GetAsync(page);
        (await admin.PostAsync(page, "curriculum-submit")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=submitted");
        (await db.ScalarAsync<long>(
                "select count(*) from platform.outbox_message where message_type = 'platform.notification.requested' and payload::text like '%' || @key || '%'",
                ("key", $"curriculum.submitted:{id:N}:{SeedIds.For("user/" + Organiser):N}")))
            .ShouldBe(1);
        await admin.GetAsync(page);
        Shown(admin.Html).ShouldContain("Waiting for the county");
        Shown(admin.Html).ShouldNotContain("Submit to the county");
        Guid adminId = SeedIds.For($"user/admin@{author.Slug}.example.org");
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, adminId))
        {
            (await scope.ServiceProvider.GetRequiredService<CurriculumLibrary>()
                    .SaveAsync(new OrganisationId(author.Id), id, new CurriculumInput(slug, "Changed", null, null, null, null, null, null), new UserId(adminId), Ct))
                .Error!.Code.ShouldBe("curriculum.under_review");
        }

        // The organiser asks for changes: a note is needed, and the submitter is told.
        string review = "/organiser/curriculum/" + id;
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/curriculum")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("organiser.curriculum.");
        Shown(organiser.Html).ShouldContain(title);
        (await organiser.GetAsync(review)).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(organiser.Html).ShouldContain("Plant cress;");
        (await organiser.PostAsync(review, "decide", ("decision", "changes"), ("note", " "))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(organiser.Html).ShouldContain("Say why, in up to 2,000 characters");
        (await organiser.PostAsync(review, "decide", ("decision", "changes"), ("note", "Say what to do if it rains.")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{review}?done=changes");
        (await db.ScalarAsync<long>(
                "select count(*) from platform.outbox_message where message_type = 'platform.notification.requested' and payload::text like '%' || @key || '%'",
                ("key", "curriculum.changes:" + id.ToString("N"))))
            .ShouldBe(1);

        // The admin reads the note, changes it, and submits it again; the organiser vets it.
        await admin.GetAsync(page);
        Shown(admin.Html).ShouldContain("Say what to do if it rains.");
        fields[2] = ("summary", "Young people grow seeds and measure them, indoors when it rains.");
        (await admin.PostAsync(page, "curriculum-save", fields)).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=saved");
        await admin.GetAsync(page);
        (await admin.PostAsync(page, "curriculum-submit")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=submitted");
        await organiser.GetAsync(review);
        (await organiser.PostAsync(review, "decide", ("decision", "vet"), ("note", "")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{review}?done=vet");
        (await db.ScalarAsync<string>("select review_state || '/' || status from workforce.curriculum where id = @id", ("id", id))).ShouldBe("vetted/published");
        (await db.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'workforce.curriculum.vetted' and @id = any(subject_ids)", ("id", id)))
            .ShouldBe(1);

        // Another organisation's staff read it in the library and adopt it for a published listing.
        using Browser staff = db.NewBrowser();
        await staff.SignInAsync($"staff@{adopter.Slug}.example.org");
        (await staff.GetAsync("/curriculum")).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(staff.Html).ShouldContain(title);
        (await staff.GetAsync("/curriculum/" + slug)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string read = Shown(staff.Html);
        read.ShouldContain("Measuring");
        read.ShouldContain("Chart template");
        read.ShouldContain("indoors when it rains");
        staff.Html.ShouldContain($"/provider/orgs/{adopter.Id}/curriculum?adopt={id}");

        SeedListing listing = db.Data.Listings.First(l => l.OrgId == adopter.Id && l.Status == "published");
        string adopterPage = $"/provider/orgs/{adopter.Id}/curriculum";
        (await staff.GetAsync($"{adopterPage}?adopt={id}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        staff.Html.ShouldNotContain("provider.curriculum.");
        (await staff.PostAsync(adopterPage, "adopt", ("curriculum", id.ToString()), ("listing", listing.Id.ToString()), ("note", "Spring term.")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{adopterPage}?done=adopted");
        await staff.GetAsync(adopterPage);
        (await staff.PostAsync(adopterPage, "adopt", ("curriculum", id.ToString()), ("listing", listing.Id.ToString()), ("note", ""))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(staff.Html).ShouldContain("Your organisation already uses this curriculum there.");

        using Browser family = db.NewBrowser();
        (await family.GetAsync("/listings/" + listing.Slug)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string listed = Shown(family.Html);
        listed.ShouldContain("The curriculum it follows");
        listed.ShouldContain(title);
        listed.ShouldContain($"written by {author.DisplayName}, vetted by the county");

        // Archived by its authors, it leaves the library and the listing; the adoption stays on record.
        await admin.GetAsync(page);
        (await admin.PostAsync(page, "curriculum-archive")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=archived");
        await family.GetAsync("/listings/" + listing.Slug);
        Shown(family.Html).ShouldNotContain(title);
        (await staff.GetAsync("/curriculum/" + slug)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await staff.GetAsync(adopterPage);
        Shown(staff.Html).ShouldContain("Archived");
        (await db.ScalarAsync<long>("select count(*) from workforce.curriculum_adoption where curriculum_id = @id", ("id", id))).ShouldBe(1);
    }

    [Fact]
    public async Task Staff_dont_write_curricula_and_a_young_person_doesnt_read_the_library()
    {
        RequireDatabase();
        SeedOrganisation org = db.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal)
            .First(o => o.Status == "approved" && db.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org"));

        Guid admin = SeedIds.For($"user/admin@{org.Slug}.example.org");
        Guid draft;
        await using (AsyncServiceScope scope = YouthEnrolment.As(db, admin))
        {
            draft = (await scope.ServiceProvider.GetRequiredService<CurriculumLibrary>().SaveAsync(new OrganisationId(org.Id), null,
                new CurriculumInput("draft-" + YouthEnrolment.Letters(), "A draft", null, null, null, null, null, null), new UserId(admin), Ct)).Value;
        }

        using Browser staff = db.NewBrowser();
        await staff.SignInAsync($"staff@{org.Slug}.example.org");
        (await staff.GetAsync($"/provider/orgs/{org.Id}/curriculum")).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(staff.Html).ShouldNotContain("Write a curriculum");
        (await staff.GetAsync($"/provider/orgs/{org.Id}/curriculum/{draft}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // An organisation's draft isn't the county's to see until it's submitted.
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/curriculum/" + draft)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        Guid youth = await YouthEnrolment.AccountAsync(db, "curriculum-youth");
        await using AsyncServiceScope young = YouthEnrolment.As(db, youth);
        (await young.ServiceProvider.GetRequiredService<CurriculumLibrary>().LibraryAsync(new UserId(youth), false, Ct)).Error!.Code
            .ShouldBe("curriculum.adults_only");
    }
}

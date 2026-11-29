using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// The curriculum library from the API (D134): an organisation's admin writes a curriculum and
/// submits it, and its programme staff can't; it can't change while it waits. An organiser who
/// belongs to the organisation can't decide on it, and an admin isn't an organiser; another
/// organiser vets it. Another organisation's staff read it and adopt it, refused another
/// organisation's listing and a second adoption, then stop using it.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class CurriculumApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private async Task<HttpClient> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        (await JsonAsync(response, status)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);

    private static async Task NoContentAsync(HttpResponseMessage response) =>
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync(Ct));

    [Fact]
    public async Task An_organisation_submits_a_curriculum_the_county_vets_it_and_another_adopts_it()
    {
        RequireDatabase();
        var orgs = api.Data.Organisations
            .Where(o => o.Status == "approved" && api.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org") && api.Data.Users.Any(u => u.Email == $"admin@{o.Slug}.example.org")
                && api.Data.Listings.Any(l => l.OrgId == o.Id && l.Status == "published"))
            .OrderBy(o => o.Slug, StringComparer.Ordinal).Take(2).ToList();
        var (author, adopter) = (orgs[0], orgs[1]);
        string slug = "maths-games-" + ApiFixture.Letters();

        using HttpClient admin = await SignedInAsync($"admin@{author.Slug}.example.org");
        using HttpClient authorStaff = await SignedInAsync($"staff@{author.Slug}.example.org");
        var body = new
        {
            slug,
            title = "Maths games",
            summary = "Card and board games that practise arithmetic.",
            ageMin = 8,
            ageMax = 11,
            licence = "cc-by-4.0",
            sessions = new[] { new { title = "Number bonds", objectives = "Make ten.", plan = "Play *Make ten*.", minutes = 45 } },
            resources = new[] { new { label = "Cards", link = "https://example.org/cards.pdf", kind = "handout", session = (int?)1 } },
        };
        string mine = $"api/v1/org/{author.Id}/curriculum";
        await ProblemAsync(await authorStaff.PostAsJsonAsync(mine, body, Ct), HttpStatusCode.Forbidden, "curriculum.forbidden");
        Guid id = (await JsonAsync(await admin.PostAsJsonAsync(mine, body, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        JsonElement written = await JsonAsync(await admin.GetAsync(Relative($"{mine}/{id}"), Ct));
        written.GetProperty("sessions").EnumerateArray().Single().GetProperty("minutes").GetInt32().ShouldBe(45);
        written.GetProperty("resources").EnumerateArray().Single().GetProperty("sessionId").GetGuid()
            .ShouldBe(written.GetProperty("sessions")[0].GetProperty("id").GetGuid());
        written.GetProperty("reviewState").GetString().ShouldBe("draft");

        await NoContentAsync(await admin.PostAsync(Relative($"{mine}/{id}/submit"), null, Ct));
        await ProblemAsync(await admin.PutAsJsonAsync($"{mine}/{id}", body, Ct), HttpStatusCode.Conflict, "curriculum.under_review");

        // An organiser who belongs to the organisation doesn't decide; an admin isn't an organiser.
        string insider = $"insider-organiser-{ApiFixture.Letters()}@example.org";
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'network_organiser';
            insert into directory.org_membership (id, tenant_id, org_id, user_id, org_role, status, joined_at)
            values (gen_random_uuid(), @t, @o, @u, 'staff', 'active', now());
            """,
            ("u", Guid.NewGuid()), ("t", api.Data.TenantId), ("e", insider), ("o", author.Id));
        using HttpClient inside = await SignedInAsync(insider);
        string vet = $"api/v1/organiser/curriculum/{id}/vet";
        await ProblemAsync(await inside.PostAsJsonAsync(vet, new { decision = "vet" }, Ct), HttpStatusCode.Forbidden, "curriculum.own");
        await ProblemAsync(await admin.PostAsJsonAsync(vet, new { decision = "vet" }, Ct), HttpStatusCode.Forbidden, "curriculum.not_organiser");

        using HttpClient organiser = await SignedInAsync(Organiser);
        JsonElement queue = await JsonAsync(await organiser.GetAsync(Relative("api/v1/organiser/curriculum"), Ct));
        queue[0].GetProperty("id").GetGuid().ShouldBe(id, "the waiting come first");
        await ProblemAsync(await organiser.PostAsJsonAsync(vet, new { decision = "reject" }, Ct), HttpStatusCode.BadRequest, "curriculum.note");
        await NoContentAsync(await organiser.PostAsJsonAsync(vet, new { decision = "vet", note = "Lovely." }, Ct));
        await ProblemAsync(await organiser.PostAsJsonAsync(vet, new { decision = "vet" }, Ct), HttpStatusCode.Conflict, "curriculum.not_submitted");

        // Another organisation's staff read it and adopt it, for their own listing only, once.
        using HttpClient staff = await SignedInAsync($"staff@{adopter.Slug}.example.org");
        (await JsonAsync(await staff.GetAsync(Relative("api/v1/curriculum"), Ct))).EnumerateArray()
            .Single(c => c.GetProperty("id").GetGuid() == id).GetProperty("authorName").GetString().ShouldBe(author.DisplayName);
        (await JsonAsync(await staff.GetAsync(Relative("api/v1/curriculum/" + slug), Ct))).GetProperty("reviewNote").GetString().ShouldBe("Lovely.");

        string adopt = $"api/v1/org/{adopter.Id}/curriculum/{id}/adopt";
        Guid theirs = api.Data.Listings.First(l => l.OrgId == author.Id && l.Status == "published").Id;
        Guid ours = api.Data.Listings.First(l => l.OrgId == adopter.Id && l.Status == "published").Id;
        await ProblemAsync(await staff.PostAsJsonAsync(adopt, new { listingId = theirs }, Ct), HttpStatusCode.NotFound, "curriculum.no_listing");
        Guid adoption = (await JsonAsync(await staff.PostAsJsonAsync(adopt, new { listingId = ours, note = "Year 4." }, Ct), HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        await ProblemAsync(await staff.PostAsJsonAsync(adopt, new { listingId = ours }, Ct), HttpStatusCode.Conflict, "curriculum.adopted");
        JsonElement used = (await JsonAsync(await staff.GetAsync(Relative($"api/v1/org/{adopter.Id}/curriculum-adoptions"), Ct))).EnumerateArray()
            .Single(a => a.GetProperty("id").GetGuid() == adoption);
        used.GetProperty("listingId").GetGuid().ShouldBe(ours);
        used.GetProperty("listingTitle").GetString().ShouldNotBeNullOrWhiteSpace("in the reader's language");
        await NoContentAsync(await staff.DeleteAsync(Relative($"api/v1/org/{adopter.Id}/curriculum-adoptions/{adoption}"), Ct));
        await ProblemAsync(await staff.DeleteAsync(Relative($"api/v1/org/{adopter.Id}/curriculum-adoptions/{adoption}"), Ct), HttpStatusCode.NotFound, "curriculum.no_adoption");
    }
}

using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BrightTime.Modules.Analytics.Research;

namespace BrightTime.Api.Tests;

/// <summary>
/// The k-anonymous research extract (D146), with no database: generalising only as far as needed,
/// groups counted in people, small groups dropped and counted, and pseudonyms that differ between
/// exports.
/// </summary>
public sealed class ResearchExtractTests
{
    private static readonly DateOnly Day = new(2026, 10, 1);

    private static ResearchSource Visit(int person, string area, string town, string category, string band = "10_14", int day = 0, Guid? listing = null) =>
        new([(byte)person, 1, 2, 3], Day.AddDays(day), listing ?? Guid.Empty, area, town, category, band, 1, 60);

    private static readonly byte[] KeyA = [.. Enumerable.Repeat((byte)1, 32)];
    private static readonly byte[] KeyB = [.. Enumerable.Repeat((byte)2, 32)];

    [Fact]
    public void Nothing_is_generalised_when_every_group_is_big_enough()
    {
        List<ResearchSource> source = [.. Enumerable.Range(1, 12).Select(p => Visit(p, "hood-a", "town-x", "arts"))];
        ResearchExtractResult result = ResearchExtract.Build(source, 5, KeyA);
        (result.Level, result.Dropped, result.People, result.Rows.Count, result.SmallestGroup).ShouldBe((0, 0, 12, 12, 12));
        result.Rows.ShouldAllBe(r => r.Area == "hood-a" && r.Category == "arts" && r.AgeBand == "10_14" && r.DaysAttended == 1 && r.Minutes == 60);
    }

    [Fact]
    public void A_small_neighbourhood_is_generalised_to_its_town()
    {
        // Twelve in one neighbourhood and three in another of the same town: 3 of 15 rows (20%) would go,
        // so neighbourhoods become the town, where all fifteen fit.
        List<ResearchSource> source = [.. Enumerable.Range(1, 12).Select(p => Visit(p, "hood-a", "town-x", "arts")), .. Enumerable.Range(13, 3).Select(p => Visit(p, "hood-b", "town-x", "arts"))];
        ResearchExtractResult result = ResearchExtract.Build(source, 5, KeyA);
        (result.Level, result.Dropped, result.Rows.Count).ShouldBe((1, 0, 15));
        result.Rows.ShouldAllBe(r => r.Area == "town-x");
    }

    [Fact]
    public void A_few_rows_in_small_groups_are_dropped_rather_than_generalising_everyone()
    {
        // Forty in one group and one alone: one row of 41 (2%) is under the 5% allowed, so it goes and nothing is generalised.
        List<ResearchSource> source = [.. Enumerable.Range(1, 40).Select(p => Visit(p, "hood-a", "town-x", "arts")), Visit(99, "hood-z", "town-y", "sport", "15_17")];
        ResearchExtractResult result = ResearchExtract.Build(source, 5, KeyA);
        (result.Level, result.Dropped, result.Rows.Count, result.SmallestGroup).ShouldBe((0, 1, 40, 40));
    }

    [Fact]
    public void Groups_count_people_not_rows_and_each_person_has_one_band()
    {
        // Four people with two days each in one group: eight days, but four people, under k = 5.
        List<ResearchSource> source = [.. Enumerable.Range(1, 4).SelectMany(p => new[] { Visit(p, "hood-a", "town-x", "arts", day: 0), Visit(p, "hood-a", "town-x", "arts", "15_17", day: 1) })];
        ResearchExtractResult result = ResearchExtract.Build(source, 5, KeyA);
        result.Rows.ShouldBeEmpty();
        result.Dropped.ShouldBe(4);
        result.Level.ShouldBe(4);

        // With k = 4 they fit: one row each, two days, the band of their latest day.
        ResearchExtractResult fits = ResearchExtract.Build(source, 4, KeyA);
        fits.Rows.Count.ShouldBe(4);
        fits.Rows.ShouldAllBe(r => r.DaysAttended == 2 && r.Minutes == 120 && r.AgeBand == "15_17");
    }

    [Fact]
    public void Pseudonyms_are_new_for_every_export_and_the_csv_says_nothing_else()
    {
        List<ResearchSource> source = [.. Enumerable.Range(1, 6).Select(p => Visit(p, "hood-a", "town-x", "arts"))];
        ResearchExtractResult a = ResearchExtract.Build(source, 5, KeyA);
        ResearchExtractResult b = ResearchExtract.Build(source, 5, KeyB);
        a.Rows.Select(r => r.Person).Intersect(b.Rows.Select(r => r.Person)).ShouldBeEmpty();
        a.Rows.Select(r => r.Person).ShouldBe(a.Rows.Select(r => r.Person).Order(StringComparer.Ordinal));
        a.Rows.ShouldAllBe(r => r.Person.Length == 16);

        string[] lines = ResearchExtract.Csv(a.Rows).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldBe("person,age_band,area,category,days_attended,minutes,programs");
        lines.Length.ShouldBe(7);
        lines[1].ShouldEndWith(",10_14,hood-a,arts,1,60,1");
    }
}

/// <summary>
/// Research exports from the API (D146). A researcher asks for an extract over a period two years
/// back, where the test has put twelve young people in one neighbourhood and three in another;
/// refusals first (too short a purpose, a period too long, k too small). The organiser who asked for
/// one of their own can't approve it; another organiser approves the researcher's with a data-use
/// agreement, and the extract is made k-anonymous (both neighbourhoods generalised, none dropped).
/// Only the researcher downloads it: a zip of the CSV and its README, audited. Approving again is
/// refused; revoked, it can't be downloaded. Another is refused with a reason the researcher sees.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class ResearchApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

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

    private async Task<string> AccountAsync(string prefix, string role)
    {
        string email = $"{prefix}-{ApiFixture.Letters()}@example.org";
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = @r;
            """,
            ("u", Guid.NewGuid()), ("t", api.Data.TenantId), ("e", email), ("r", role));
        return email;
    }

    private const string Purpose = "To see whether after-school programs reach young people in every part of the county equally.";

    [Fact]
    public async Task An_export_is_asked_for_approved_by_someone_else_made_k_anonymous_and_downloaded_by_its_requester()
    {
        RequireDatabase();
        Guid tenant = api.Data.TenantId;
        using HttpClient researcher = await SignedInAsync(await AccountAsync("researcher", "researcher"));
        using HttpClient organiser = await SignedInAsync(Organiser);
        using HttpClient second = await SignedInAsync(await AccountAsync("second-organiser", "network_organiser"));

        // Facts two years back: twelve young people in one neighbourhood, three in another.
        DateOnly day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-700);
        Guid[] hoods = [Guid.NewGuid(), Guid.NewGuid()];
        string letters = ApiFixture.Letters();
        Guid listing = Guid.NewGuid();
        await api.ExecuteAsync(
            "insert into platform.neighbourhood (id, tenant_id, code, kind) values (@a, @t, @ca, 'neighbourhood'), (@b, @t, @cb, 'neighbourhood')",
            ("a", hoods[0]), ("b", hoods[1]), ("t", tenant), ("ca", $"research-{letters}-a"), ("cb", $"research-{letters}-b"));
        for (int i = 0; i < 15; i++)
        {
            await api.ExecuteAsync(
                """
                insert into analytics.participation_youth_day (tenant_id, activity_date, youth_key, listing_id, neighbourhood_id, age_band, present_count, attendance_minutes)
                values (@t, @d, @k, @l, @h, '10_14', 1, 45)
                """,
                ("t", tenant), ("d", day), ("k", System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), ("l", listing), ("h", i < 12 ? hoods[0] : hoods[1]));
        }

        try
        {
            object Ask(string purpose, DateOnly from, DateOnly to, int k) => new { purpose, from = from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), to = to.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), k };
            await ProblemAsync(await researcher.PostAsJsonAsync("api/v1/research/exports", Ask("For a study.", day, day.AddDays(1), 5), Ct), HttpStatusCode.BadRequest, "research.purpose");
            await ProblemAsync(await researcher.PostAsJsonAsync("api/v1/research/exports", Ask(Purpose, day.AddDays(-800), day, 5), Ct), HttpStatusCode.BadRequest, "research.period");
            await ProblemAsync(await researcher.PostAsJsonAsync("api/v1/research/exports", Ask(Purpose, day, day.AddDays(1), 3), Ct), HttpStatusCode.BadRequest, "research.k");

            Guid mine = (await JsonAsync(await organiser.PostAsJsonAsync("api/v1/research/exports", Ask(Purpose, day, day.AddDays(1), 5), Ct), HttpStatusCode.Created))
                .GetProperty("id").GetGuid();
            await ProblemAsync(await organiser.PostAsJsonAsync($"api/v1/organiser/research/exports/{mine}/approve", new { duaReference = "DUA-1" }, Ct), HttpStatusCode.Forbidden, "research.own");

            Guid export = (await JsonAsync(await researcher.PostAsJsonAsync("api/v1/research/exports", Ask(Purpose, day, day.AddDays(1), 5), Ct), HttpStatusCode.Created))
                .GetProperty("id").GetGuid();
            await ProblemAsync(await researcher.PostAsJsonAsync($"api/v1/organiser/research/exports/{export}/approve", new { duaReference = "DUA-7" }, Ct), HttpStatusCode.Forbidden, "research.forbidden");
            await ProblemAsync(await organiser.PostAsJsonAsync($"api/v1/organiser/research/exports/{export}/approve", new { duaReference = "" }, Ct), HttpStatusCode.BadRequest, "research.dua");
            await NoContentAsync(await organiser.PostAsJsonAsync($"api/v1/organiser/research/exports/{export}/approve", new { duaReference = "DUA-2026-014" }, Ct));
            await ProblemAsync(await second.PostAsJsonAsync($"api/v1/organiser/research/exports/{export}/approve", new { duaReference = "DUA-2026-015" }, Ct), HttpStatusCode.Conflict, "research.state");

            // The organisers see who asked; the researcher sees it ready.
            JsonElement listed = (await JsonAsync(await second.GetAsync(new Uri("api/v1/organiser/research/exports", UriKind.Relative), Ct)))
                .EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == export);
            (listed.GetProperty("state").GetString(), listed.GetProperty("rows").GetInt32(), listed.GetProperty("dropped").GetInt32(), listed.GetProperty("level").GetInt32())
                .ShouldBe(("available", 15, 0, 1));
            listed.GetProperty("requestedBy").GetString()!.ShouldStartWith("researcher-");
            JsonElement seen = (await JsonAsync(await researcher.GetAsync(new Uri("api/v1/research/exports", UriKind.Relative), Ct))).EnumerateArray().Single();
            (seen.GetProperty("state").GetString(), seen.GetProperty("mine").GetBoolean(), seen.GetProperty("requestedBy").ValueKind).ShouldBe(("available", true, JsonValueKind.Null));

            // Only its requester downloads it: the CSV and its README.
            await ProblemAsync(await organiser.GetAsync(new Uri($"api/v1/research/exports/{export}/download", UriKind.Relative), Ct), HttpStatusCode.NotFound, "research.no_export");
            HttpResponseMessage download = await researcher.GetAsync(new Uri($"api/v1/research/exports/{export}/download", UriKind.Relative), Ct);
            download.StatusCode.ShouldBe(HttpStatusCode.OK);
            download.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
            using (ZipArchive zip = new(new MemoryStream(await download.Content.ReadAsByteArrayAsync(Ct))))
            {
                using StreamReader csv = new(await zip.GetEntry("research.csv")!.OpenAsync(Ct), Encoding.UTF8);
                string[] lines = (await csv.ReadToEndAsync(Ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                lines.Length.ShouldBe(16);
                lines.Skip(1).ShouldAllBe(l => l.EndsWith(",10_14,county,any,1,45,1", StringComparison.Ordinal));
                using StreamReader readme = new(await zip.GetEntry("README.txt")!.OpenAsync(Ct), Encoding.UTF8);
                string text = await readme.ReadToEndAsync(Ct);
                text.ShouldContain(Purpose);
                text.ShouldContain("DUA-2026-014");
                text.ShouldContain("at least 5 people");
            }

            (await api.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'analytics.research_export.downloaded' and @e = any(subject_ids)", ("e", export))).ShouldBe(1);

            // Withdrawn: gone.
            await NoContentAsync(await second.PostAsync(new Uri($"api/v1/organiser/research/exports/{export}/revoke", UriKind.Relative), null, Ct));
            await ProblemAsync(await researcher.GetAsync(new Uri($"api/v1/research/exports/{export}/download", UriKind.Relative), Ct), HttpStatusCode.Conflict, "research.unavailable");
            (await api.ScalarAsync<bool>("select artifact is null from analytics.research_export where id = @e", ("e", export))).ShouldBeTrue();

            // Refused, with the reason the requester reads.
            await ProblemAsync(await second.PostAsJsonAsync($"api/v1/organiser/research/exports/{mine}/reject", new { note = "" }, Ct), HttpStatusCode.BadRequest, "research.note");
            await NoContentAsync(await second.PostAsJsonAsync($"api/v1/organiser/research/exports/{mine}/reject", new { note = "No data-use agreement covers this yet." }, Ct));
            JsonElement refused = (await JsonAsync(await organiser.GetAsync(new Uri("api/v1/research/exports", UriKind.Relative), Ct))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == mine);
            (refused.GetProperty("state").GetString(), refused.GetProperty("decisionNote").GetString()).ShouldBe(("rejected", "No data-use agreement covers this yet."));

            await ProblemAsync(await (await SignedInAsync(await AccountAsync("plain", "adult"))).GetAsync(new Uri("api/v1/research/exports", UriKind.Relative), Ct),
                HttpStatusCode.Forbidden, "research.forbidden");
        }
        finally
        {
            await api.ExecuteAsync(
                """
                delete from analytics.participation_youth_day where listing_id = @l;
                delete from analytics.research_export where purpose = @p;
                delete from platform.neighbourhood where id = any(@h);
                """,
                ("l", listing), ("p", Purpose), ("h", hoods));
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BrightTime.Modules.Landscape.Contracts;
using BrightTime.Modules.Landscape.Supply;
using BrightTime.Modules.Opportunities.Contracts;

namespace BrightTime.Api.Tests;

/// <summary>
/// Supply against need from the API (D141). Two neighbourhoods of the test's own, with programs
/// at their sites: one free for ages 8 to 12 at a site in each (its 30 seats split), one for 14 to
/// 16 at 50 dollars in a category, one with no ages or capacity on a sliding scale; and three that
/// don't count (no meeting in the window, online only, a draft). A census file with problems loads
/// nothing and names each line; a good one loads, works out 5 to 17 (its margin from the parts'),
/// and supply is worked out again: programs, seats, free seats, seats per 1,000 and the middle
/// price, by band and by category. Loading a year again replaces only the neighbourhoods in the
/// file. Someone without the permissions is refused.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class SupplyApiTests(ApiFixture api)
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

    private static async Task<HttpResponseMessage> LoadAsync(HttpClient client, string csv, int year, string source = "acs5")
    {
        using StringContent body = new(csv, Encoding.UTF8, "text/csv");
        return await client.PostAsync(new Uri($"api/v1/organiser/census?year={year}&source={source}", UriKind.Relative), body, Ct);
    }

    private static async Task<JsonElement> RowAsync(HttpClient client, Guid hood, string band, Guid? category = null)
    {
        JsonElement view = await JsonAsync(await client.GetAsync(
            new Uri($"api/v1/landscape/supply?ageBand={band}" + (category is { } c ? $"&category={c}" : ""), UriKind.Relative), Ct));
        return view.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("neighbourhoodId").GetGuid() == hood);
    }

    /// <summary>A neighbourhood with no outline (so off the public map), named, and an active site in it.</summary>
    private async Task<(Guid Hood, string Code, Guid Site)> PlaceAsync(Guid org, string letters, string suffix)
    {
        Guid hood = Guid.NewGuid();
        Guid site = Guid.NewGuid();
        string code = $"supply-{letters}-{suffix}";
        await api.ExecuteAsync(
            """
            insert into platform.neighbourhood (id, tenant_id, code, kind) values (@h, @t, @c, 'neighbourhood');
            insert into platform.neighbourhood_name (neighbourhood_id, locale, name) values (@h, 'en', @n);
            insert into directory.site (id, tenant_id, org_id, name, neighbourhood_id, is_address_public) values (@s, @t, @o, @n, @h, false);
            """,
            ("h", hood), ("t", api.Data.TenantId), ("c", code), ("n", $"Supply test {letters} {suffix}"), ("s", site), ("o", org));
        return (hood, code, site);
    }

    /// <summary>A program at the sites, with one meeting <paramref name="meetsInDays"/> days from now.</summary>
    private async Task<Guid> ProgramAsync(
        Guid org, Guid[] sites, int? ageMin, int? ageMax, int? capacity, string costModel, int? costMin, int? costMax,
        int meetsInDays = 10, string modality = "in_person", string status = "published", Guid? category = null)
    {
        Guid listing = Guid.NewGuid();
        Guid session = Guid.NewGuid();
        DateTimeOffset at = DateTimeOffset.UtcNow.AddDays(meetsInDays);
        await api.ExecuteAsync(
            """
            insert into opportunity.listing (id, tenant_id, org_id, kind, slug, title, summary, status, published_at, age_min, age_max,
                                             modality, virtual_url, cost_model, cost_cents_min, cost_cents_max, registration_mode, capacity_total)
            values (@l, @t, @o, 'program', @slug, 'Supply test program', 'For counting supply.', @status,
                    case when @status = 'published' then now() end, @amin, @amax, @modality,
                    case when @modality = 'virtual' then 'https://example.org/meet' end, @cost, @cmin, @cmax, 'none', @cap);
            insert into opportunity.listing_site (listing_id, site_id) select @l, unnest(@sites);
            insert into opportunity.listing_session (id, tenant_id, listing_id, timezone, starts_on, start_time, end_time)
            values (@s, @t, @l, 'America/New_York', current_date - 60, '15:00', '16:00');
            insert into opportunity.listing_occurrence (tenant_id, listing_id, session_id, starts_at, ends_at, day_of_week, is_cancelled)
            values (@t, @l, @s, @at, @at + interval '1 hour', 1, false);
            """,
            ("l", listing), ("t", api.Data.TenantId), ("o", org), ("slug", "supply-test-" + listing.ToString("N")), ("status", status),
            ("amin", ageMin is { } a ? (short)a : DBNull.Value), ("amax", ageMax is { } b ? (short)b : DBNull.Value), ("modality", modality),
            ("cost", costModel), ("cmin", costMin is { } c ? c : DBNull.Value), ("cmax", costMax is { } d ? d : DBNull.Value),
            ("cap", capacity is { } e ? e : DBNull.Value), ("sites", sites), ("s", session), ("at", at));
        if (category is { } term)
        {
            await api.ExecuteAsync("insert into opportunity.listing_term (listing_id, term_id, is_primary) values (@l, @c, true)", ("l", listing), ("c", term));
        }

        return listing;
    }

    [Fact]
    public async Task Census_loads_all_or_nothing_and_supply_counts_running_programs_against_it()
    {
        RequireDatabase();
        using HttpClient organiser = await SignedInAsync(Organiser);
        Guid org = await api.ScalarAsync<Guid>("select id from directory.organisation where tenant_id = @t order by id limit 1", ("t", api.Data.TenantId));
        Guid category = await api.ScalarAsync<Guid>(
            "select id from platform.taxonomy_term where tenant_id = @t and vocabulary = 'category' and parent_id is null order by code limit 1", ("t", api.Data.TenantId));
        string letters = ApiFixture.Letters();
        (Guid hood1, string code1, Guid site1) = await PlaceAsync(org, letters, "one");
        (Guid hood2, string code2, Guid site2) = await PlaceAsync(org, letters, "two");
        List<Guid> listings = [];
        int year = DateTime.UtcNow.Year - 2;
        try
        {
            // Counted: free, 8 to 12, 30 seats over two sites; 14 to 16 at $50 in a category; no ages or capacity, sliding from $10.
            listings.Add(await ProgramAsync(org, [site1, site2], 8, 12, 30, "free", null, null));
            listings.Add(await ProgramAsync(org, [site1], 14, 16, 20, "fixed", 5000, null, category: category));
            listings.Add(await ProgramAsync(org, [site1], null, null, null, "sliding_scale", 1000, 3000));
            // Not counted: its only meeting is past the window; online only; a draft.
            listings.Add(await ProgramAsync(org, [site1], 8, 12, 50, "free", null, null, meetsInDays: SupplyAndNeed.WindowDays + 5));
            listings.Add(await ProgramAsync(org, [site1], 8, 12, 50, "free", null, null, modality: "virtual"));
            listings.Add(await ProgramAsync(org, [site1], 8, 12, 50, "free", null, null, status: "draft"));

            // A file with problems loads nothing, and names each line.
            JsonElement refused = await JsonAsync(await LoadAsync(organiser,
                $"neighbourhood,age_band,population,margin_of_error\n{code1},5_9,400,30\nno-such-place,5_9,10,\n{code1},6_8,10,\n{code1},10_14,-3,\n{code1},5_9,401,\n{code2},15_17,40,abc\n", year));
            refused.GetProperty("rows").GetInt32().ShouldBe(0);
            refused.GetProperty("problems").EnumerateArray().Select(p => (p.GetProperty("line").GetInt32(), p.GetProperty("code").GetString()))
                .ShouldBe([(3, "census.import_neighbourhood"), (4, "census.import_band"), (5, "census.import_population"), (6, "census.import_duplicate"), (7, "census.import_margin")]);
            (await api.ScalarAsync<long>("select count(*) from landscape.census_denominator where neighbourhood_id = any(@h)", ("h", new[] { hood1, hood2 }))).ShouldBe(0);

            await ProblemAsync(await LoadAsync(organiser, $"neighbourhood,age_band,population\n{code1},5_9,1\n", 1980), HttpStatusCode.BadRequest, "census.vintage");
            await ProblemAsync(await LoadAsync(organiser, $"neighbourhood,age_band,population\n{code1},5_9,1\n", year, "guesswork"), HttpStatusCode.BadRequest, "census.source");
            await ProblemAsync(await LoadAsync(organiser, $"place,band,people\n{code1},5_9,1\n", year), HttpStatusCode.BadRequest, "census.import_header");

            // A good one: 5 to 17 from the parts, its margin the root of the sum of their squares when every part has one.
            JsonElement loaded = await JsonAsync(await LoadAsync(organiser,
                $"neighbourhood,age_band,population,margin_of_error\n{code1},5_9,400,30\n{code1},10_14,300,40\n{code1},15_17,300,\n{code2},5_9,100,30\n{code2},10_14,100,40\n{code2},15_17,50,0\n", year));
            loaded.GetProperty("neighbourhoods").GetInt32().ShouldBe(2);
            loaded.GetProperty("rows").GetInt32().ShouldBe(8);
            JsonElement vintage = (await JsonAsync(await organiser.GetAsync(new Uri("api/v1/organiser/census", UriKind.Relative), Ct)))
                .EnumerateArray().First(v => v.GetProperty("year").GetInt32() == year);
            vintage.GetProperty("source").GetString().ShouldBe("acs5");

            // All of school age: A (15 of its 30), B and C in the first; their lowest prices 0, 5000 and 1000.
            JsonElement one = await RowAsync(organiser, hood1, SupplyAgeBands.SchoolAge);
            one.GetProperty("population").GetInt32().ShouldBe(1000);
            one.GetProperty("marginOfError").ValueKind.ShouldBe(JsonValueKind.Null);
            one.GetProperty("vintage").GetInt32().ShouldBe(year);
            one.GetProperty("programs").GetInt32().ShouldBe(3);
            one.GetProperty("seats").GetInt32().ShouldBe(35);
            one.GetProperty("freeSeats").GetInt32().ShouldBe(15);
            one.GetProperty("seatsPer1000").GetDecimal().ShouldBe(35m);
            one.GetProperty("medianCostCents").GetInt32().ShouldBe(1000);

            JsonElement two = await RowAsync(organiser, hood2, SupplyAgeBands.SchoolAge);
            two.GetProperty("population").GetInt32().ShouldBe(250);
            two.GetProperty("marginOfError").GetInt32().ShouldBe(50);
            two.GetProperty("programs").GetInt32().ShouldBe(1);
            two.GetProperty("seats").GetInt32().ShouldBe(15);
            two.GetProperty("seatsPer1000").GetDecimal().ShouldBe(60m);

            // By band: a program counts where its ages overlap; one with none counts everywhere.
            JsonElement young = await RowAsync(organiser, hood1, SupplyAgeBands.FiveToNine);
            (young.GetProperty("programs").GetInt32(), young.GetProperty("seats").GetInt32(), young.GetProperty("seatsPer1000").GetDecimal(), young.GetProperty("medianCostCents").GetInt32())
                .ShouldBe((2, 15, 37.5m, 500));
            JsonElement middle = await RowAsync(organiser, hood1, SupplyAgeBands.TenToFourteen);
            (middle.GetProperty("programs").GetInt32(), middle.GetProperty("seats").GetInt32()).ShouldBe((3, 35));
            JsonElement older = await RowAsync(organiser, hood1, SupplyAgeBands.FifteenToSeventeen);
            (older.GetProperty("programs").GetInt32(), older.GetProperty("seats").GetInt32(), older.GetProperty("freeSeats").GetInt32(), older.GetProperty("medianCostCents").GetInt32())
                .ShouldBe((2, 20, 0, 3000));

            // By category: only B, and the category is offered to filter by.
            JsonElement categorised = await RowAsync(organiser, hood1, SupplyAgeBands.SchoolAge, category);
            (categorised.GetProperty("programs").GetInt32(), categorised.GetProperty("seats").GetInt32()).ShouldBe((1, 20));
            JsonElement view = await JsonAsync(await organiser.GetAsync(new Uri("api/v1/landscape/supply", UriKind.Relative), Ct));
            view.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).ShouldContain(category);
            view.GetProperty("ageBand").GetString().ShouldBe(SupplyAgeBands.SchoolAge);
            await ProblemAsync(await organiser.GetAsync(new Uri("api/v1/landscape/supply?ageBand=6_8", UriKind.Relative), Ct), HttpStatusCode.BadRequest, "supply.age_band");

            // The desert score (D143, M7's acceptance test): explained by its drivers alone. Each
            // score is its drivers' points added up; the seats driver is the supply figure above;
            // reach is left out (no centre) and so are barriers (no survey responses).
            JsonElement deserts = await JsonAsync(await organiser.GetAsync(new Uri("api/v1/landscape/deserts?ageBand=5_17", UriKind.Relative), Ct));
            deserts.GetProperty("weights").GetProperty("seats").GetInt32().ShouldBe(30);
            foreach ((Guid hood, decimal per1000) in new[] { (hood1, 35m), (hood2, 60m) })
            {
                JsonElement desert = deserts.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("neighbourhoodId").GetGuid() == hood);
                JsonElement breakdown = desert.GetProperty("breakdown");
                desert.GetProperty("score").GetDecimal().ShouldBe(breakdown.GetProperty("drivers").EnumerateArray().Sum(d => d.GetProperty("points").GetDecimal()));
                JsonElement seatsDriver = breakdown.GetProperty("drivers").EnumerateArray().Single(d => d.GetProperty("key").GetString() == "seats");
                seatsDriver.GetProperty("value").GetDecimal().ShouldBe(per1000);
                breakdown.GetProperty("drivers").EnumerateArray().Select(d => d.GetProperty("key").GetString()).ShouldBe(["seats", "free", "age_gaps"]);
                breakdown.GetProperty("leftOut").EnumerateArray().Select(l => (l.GetProperty("key").GetString(), l.GetProperty("reason").GetString()))
                    .ShouldBe([("reach", "no_centre"), ("barriers", "too_few_responses")]);
                desert.GetProperty("rank").GetInt32().ShouldBeGreaterThan(0);
            }

            await ProblemAsync(await organiser.GetAsync(new Uri("api/v1/landscape/deserts?ageBand=6_8", UriKind.Relative), Ct), HttpStatusCode.BadRequest, "supply.age_band");

            // The same year again, for the first neighbourhood only: its figures replaced, the second's kept.
            await JsonAsync(await LoadAsync(organiser, $"neighbourhood,age_band,population\n{code1},5_17,700\n", year));
            (await api.ScalarAsync<long>("select count(*) from landscape.census_denominator where neighbourhood_id = @h", ("h", hood1))).ShouldBe(1);
            (await api.ScalarAsync<long>("select count(*) from landscape.census_denominator where neighbourhood_id = @h", ("h", hood2))).ShouldBe(4);
            (await RowAsync(organiser, hood1, SupplyAgeBands.SchoolAge)).GetProperty("seatsPer1000").GetDecimal().ShouldBe(50m);
            (await RowAsync(organiser, hood1, SupplyAgeBands.FiveToNine)).GetProperty("population").ValueKind.ShouldBe(JsonValueKind.Null);

            // Worked out on request too; loading is audited, with no one's data in it.
            (await JsonAsync(await organiser.PostAsync(new Uri("api/v1/landscape/supply/compute", UriKind.Relative), null, Ct))).GetProperty("rows").GetInt32().ShouldBeGreaterThan(0);
            (await api.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'landscape.census.loaded' and detail->>'year' = @y", ("y", year.ToString(System.Globalization.CultureInfo.InvariantCulture))))
                .ShouldBeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await api.ExecuteAsync(
                """
                delete from opportunity.listing where id = any(@l);
                delete from directory.site where id = any(@s);
                delete from platform.neighbourhood where id = any(@h);
                """,
                ("l", listings.ToArray()), ("s", new[] { site1, site2 }), ("h", new[] { hood1, hood2 }));
        }
    }

    [Fact]
    public async Task Without_the_permissions_supply_and_census_are_refused()
    {
        RequireDatabase();
        string email = $"supply-adult-{ApiFixture.Letters()}@example.org";
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'adult';
            """,
            ("u", Guid.NewGuid()), ("t", api.Data.TenantId), ("e", email));
        using HttpClient adult = await SignedInAsync(email);
        await ProblemAsync(await adult.GetAsync(new Uri("api/v1/landscape/supply", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "supply.forbidden");
        await ProblemAsync(await adult.PostAsync(new Uri("api/v1/landscape/supply/compute", UriKind.Relative), null, Ct), HttpStatusCode.Forbidden, "supply.forbidden");
        await ProblemAsync(await adult.GetAsync(new Uri("api/v1/organiser/census", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "census.forbidden");
        await ProblemAsync(await LoadAsync(adult, "neighbourhood,age_band,population\nx,5_9,1\n", DateTime.UtcNow.Year - 2), HttpStatusCode.Forbidden, "census.forbidden");
    }
}

/// <summary>The arithmetic of supply against need (D141), with no database.</summary>
public sealed class SupplyMathTests
{
    [Theory]
    [InlineData(8, 12, "5_9", true)]
    [InlineData(8, 12, "15_17", false)]
    [InlineData(14, 16, "10_14", true)]
    [InlineData(null, null, "15_17", true)]
    [InlineData(null, 4, "5_9", false)]
    [InlineData(18, null, "5_17", false)]
    public void A_program_counts_in_every_band_its_ages_overlap(int? min, int? max, string band, bool counts) =>
        SupplyMath.Overlaps(min, max, band).ShouldBe(counts);

    [Fact]
    public void The_middle_price_and_seats_per_thousand()
    {
        SupplyMath.Median([]).ShouldBeNull();
        SupplyMath.Median([7]).ShouldBe(7);
        SupplyMath.Median([5000, 0, 1000]).ShouldBe(1000);
        SupplyMath.Median([0, 1000]).ShouldBe(500);
        SupplyMath.Median([1, 2]).ShouldBe(2);
        SupplyMath.Per1000(15, 400).ShouldBe(37.5m);
        SupplyMath.Per1000(1, 3).ShouldBe(333.33m);
        SupplyMath.Per1000(10, 0).ShouldBeNull();
        SupplyMath.Per1000(10, null).ShouldBeNull();
    }

    [Fact]
    public void Every_neighbourhood_and_band_gets_a_row_with_the_seats_within_reach()
    {
        Guid hood = Guid.NewGuid();
        Guid other = Guid.NewGuid();
        Guid centreless = Guid.NewGuid();
        Guid category = Guid.NewGuid();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid(), s4 = Guid.NewGuid();
        SupplyProgram[] programs =
        [
            new(a, s1, hood, null, null, 8, 12, 7.5m, true, 0, category),
            new(b, s2, hood, null, null, 8, 12, 7.5m, false, 2000, null),
            new(c, s3, hood, null, null, 15, 17, null, false, null, null),
            // b's other site, in the other neighbourhood: its price counts once wherever it is.
            new(b, s4, other, null, null, 8, 12, 7.5m, false, 2000, null),
        ];
        Dictionary<(Guid, Guid), int> quickest = new()
        {
            [(hood, s1)] = 10,
            [(hood, s2)] = 46,
            [(hood, s4)] = 45,
            [(other, s4)] = 5,
        };
        IReadOnlyList<SupplyMetric> rows = SupplyMath.Rows(
            [hood, other, centreless], programs, [new CensusFigure(hood, "5_9", 300, 20, 2024)], quickest, new HashSet<Guid> { hood, other });

        rows.Count(r => r.CategoryId is null).ShouldBe(12);
        SupplyMetric young = rows.Single(r => r.NeighbourhoodId == hood && r.AgeBand == "5_9" && r.CategoryId is null);
        (young.Programs, young.Seats, young.FreeSeats, young.Population, young.SeatsPer1000, young.MedianCostCents).ShouldBe((2, 15, 8, 300, 50m, 1000));

        // Within reach: s1 at 10 minutes and s4 at exactly 45, not s2 at 46.
        (young.ReachableSeats, young.ReachablePer1000).ShouldBe((15, 50m));
        SupplyMetric older = rows.Single(r => r.NeighbourhoodId == hood && r.AgeBand == "15_17" && r.CategoryId is null);
        (older.Programs, older.Seats, older.Population, older.SeatsPer1000, older.MedianCostCents, older.ReachableSeats).ShouldBe((1, 0, null, null, null, 0));
        SupplyMetric elsewhere = rows.Single(r => r.NeighbourhoodId == other && r.AgeBand == "5_9" && r.CategoryId is null);
        (elsewhere.Programs, elsewhere.Seats, elsewhere.MedianCostCents, elsewhere.ReachableSeats, elsewhere.ReachablePer1000).ShouldBe((1, 8, 2000, 8, null));

        // Categories where there are programs, or programs within reach; none from the other neighbourhood.
        rows.Where(r => r.CategoryId == category && r.NeighbourhoodId == hood).Select(r => r.AgeBand).ShouldBe(["5_17", "5_9", "10_14"], ignoreOrder: true);
        rows.Single(r => r.CategoryId == category && r.NeighbourhoodId == hood && r.AgeBand == "5_9").ReachableSeats.ShouldBe(8);
        rows.ShouldNotContain(r => r.CategoryId == category && r.NeighbourhoodId != hood);

        // With no centre, what's within reach is unknown rather than none.
        rows.Where(r => r.NeighbourhoodId == centreless).ShouldAllBe(r => r.Programs == 0 && r.ReachableSeats == null && r.CategoryId == null);
    }

    [Fact]
    public void The_nightly_run_is_at_two_in_the_countys_morning()
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        SupplyJobHandler.NextRun(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero), zone)
            .ShouldBe(new DateTimeOffset(2026, 12, 1, 7, 0, 0, TimeSpan.Zero));
        SupplyJobHandler.NextRun(new DateTimeOffset(2026, 12, 1, 6, 59, 0, TimeSpan.Zero), zone)
            .ShouldBe(new DateTimeOffset(2026, 12, 1, 7, 0, 0, TimeSpan.Zero));
    }
}

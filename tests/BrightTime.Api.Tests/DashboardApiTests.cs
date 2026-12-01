using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrightTime.Modules.Analytics.Contracts;
using BrightTime.Modules.Attendance.Contracts;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Rollup;

namespace BrightTime.Api.Tests;

/// <summary>
/// The analytics rollup and the ecosystem dashboard from the API (D144). Twelve young people come
/// to a program in one neighbourhood of the test's own and three to one in another; the first
/// program has 30 seats, 12 filled and two waiting. Rolled up on request: the facts hold keyed
/// pseudonyms, never a household member's id, and the same key on a second run; the seats and the
/// waitlist are counted. The dashboard hides the three, shows the county's totals, and refuses a
/// period or breakdown not on its list, and anyone without the permission.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class DashboardApiTests(ApiFixture api)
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

    [Fact]
    public async Task The_rollup_stores_pseudonymous_facts_and_the_dashboard_hides_small_counts()
    {
        RequireDatabase();
        using HttpClient organiser = await SignedInAsync(Organiser);
        Guid tenant = api.Data.TenantId;
        Guid org = api.Data.Organisations.Where(o => o.Status == "approved").OrderBy(o => o.Id).First().Id;
        Guid otherOrg = api.Data.Organisations.Where(o => o.Status == "approved" && o.Id != org).OrderBy(o => o.Id).First().Id;
        string letters = ApiFixture.Letters();
        Guid owner = Guid.NewGuid();
        Guid profile = Guid.NewGuid();
        Guid[] hoods = [Guid.NewGuid(), Guid.NewGuid()];
        Guid[] sites = [Guid.NewGuid(), Guid.NewGuid()];
        Guid[] listings = [Guid.NewGuid(), Guid.NewGuid()];
        Guid pool = Guid.NewGuid();
        string email = $"dash-owner-{letters}@example.org";
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'adult';
            insert into enrollment.family_profile (id, tenant_id, owner_user_id) values (@p, @t, @u);
            insert into platform.neighbourhood (id, tenant_id, code, kind) values (@h1, @t, @c1, 'neighbourhood'), (@h2, @t, @c2, 'neighbourhood');
            insert into platform.neighbourhood_name (neighbourhood_id, locale, name) values (@h1, 'en', @n1), (@h2, 'en', @n2);
            insert into directory.site (id, tenant_id, org_id, name, neighbourhood_id, is_address_public)
            values (@s1, @t, @o, 'Dashboard site one', @h1, false), (@s2, @t, @o, 'Dashboard site two', @h2, false);
            insert into opportunity.listing (id, tenant_id, org_id, kind, slug, title, summary, status, published_at, modality, cost_model, registration_mode, capacity_total)
            values (@l1, @t, @o, 'program', @slug1, 'Dashboard program one', 'For the dashboard.', 'published', now(), 'in_person', 'free', 'builtin', 30),
                   (@l2, @t, @o, 'program', @slug2, 'Dashboard program two', 'For the dashboard.', 'published', now(), 'in_person', 'free', 'none', null);
            insert into opportunity.listing_site (listing_id, site_id) values (@l1, @s1), (@l2, @s2);
            insert into enrollment.seat_pool (id, tenant_id, listing_id, capacity, seats_taken) values (@pool, @t, @l1, 30, 12);
            """,
            ("u", owner), ("t", tenant), ("e", email), ("p", profile), ("h1", hoods[0]), ("h2", hoods[1]),
            ("c1", $"dash-{letters}-one"), ("c2", $"dash-{letters}-two"), ("n1", $"Dashboard {letters} one"), ("n2", $"Dashboard {letters} two"),
            ("s1", sites[0]), ("s2", sites[1]), ("o", org), ("l1", listings[0]), ("l2", listings[1]),
            ("slug1", "dash-" + listings[0].ToString("N")), ("slug2", "dash-" + listings[1].ToString("N")), ("pool", pool));

        // Fifteen young people, aged 7 and 12 by turns: twelve at the first program, three at the
        // second, each there yesterday; two more waiting for the first; and one at the first who
        // was absent, so wasn't served (D146).
        List<Guid> members = [];
        DateTimeOffset yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        for (int i = 0; i < 18; i++)
        {
            Guid member = Guid.NewGuid();
            Guid enrolment = Guid.NewGuid();
            members.Add(member);
            DateOnly born = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(i % 2 == 0 ? -7 : -12).AddMonths(-2);
            bool waiting = i is 15 or 16;
            Guid listing = i < 12 || i >= 15 ? listings[0] : listings[1];
            await api.ExecuteAsync(
                """
                insert into enrollment.family_member (id, tenant_id, family_profile_id, member_role, first_name_enc, last_name_enc, date_of_birth_enc, birth_month)
                values (@m, @t, @p, 'youth', '\x00'::bytea, '\x00'::bytea, '\x00'::bytea, @b);
                insert into enrollment.enrollment (id, tenant_id, listing_id, seat_pool_id, family_member_id, org_id, seat_kind, waitlist_position, status)
                values (@e, @t, @l, case when @l = @l1 then @pool end, @m, @o, case when @w then 'waitlist' else 'enrolled' end, case when @w then @pos end, 'active');
                """,
                ("m", member), ("t", tenant), ("p", profile), ("b", new DateOnly(born.Year, born.Month, 1)), ("e", enrolment), ("l", listing), ("l1", listings[0]),
                ("pool", pool), ("o", org), ("w", waiting), ("pos", i - 14));
            if (!waiting)
            {
                await api.ExecuteAsync(
                    """
                    insert into attendance.attendance_record (id, tenant_id, org_id, listing_id, enrollment_id, occurrence_starts_at, state, minutes_attended)
                    values (gen_random_uuid(), @t, @o, @l, @e, @at, @state, 60)
                    """,
                    ("t", tenant), ("o", org), ("l", listing), ("e", enrolment), ("at", yesterday), ("state", i == 17 ? "absent" : "present"));
            }
        }

        try
        {
            JsonElement rolled = await JsonAsync(await organiser.PostAsync(new Uri("api/v1/landscape/dashboard/refresh", UriKind.Relative), null, Ct));
            rolled.GetProperty("attendanceRecords").GetInt32().ShouldBeGreaterThanOrEqualTo(15);

            // Pseudonyms only: twelve keys for the first neighbourhood, none of them a member's id, the same on a second run.
            (await api.ScalarAsync<long>("select count(distinct youth_key) from analytics.participation_youth_day where neighbourhood_id = @h", ("h", hoods[0]))).ShouldBe(12);
            (await api.ScalarAsync<long>("select count(*) from analytics.participation_youth_day where youth_key = any(@m)",
                ("m", members.Select(m => m.ToByteArray()).ToArray()))).ShouldBe(0);
            byte[] firstKey = await api.ScalarAsync<byte[]>("select min(youth_key) from analytics.participation_youth_day where neighbourhood_id = @h", ("h", hoods[0]));
            await JsonAsync(await organiser.PostAsync(new Uri("api/v1/landscape/dashboard/refresh", UriKind.Relative), null, Ct));
            (await api.ScalarAsync<byte[]>("select min(youth_key) from analytics.participation_youth_day where neighbourhood_id = @h", ("h", hoods[0]))).ShouldBe(firstKey);
            (await api.ScalarAsync<long>("select sum(present_count) from analytics.participation_daily where neighbourhood_id = @h", ("h", hoods[0]))).ShouldBe(12);
            (await api.ScalarAsync<long>("select sum(absent_count) from analytics.participation_daily where neighbourhood_id = @h", ("h", hoods[0]))).ShouldBe(1);
            (await api.ScalarAsync<long>("select sum(present_count) from analytics.participation_youth_day where neighbourhood_id = @h", ("h", hoods[0]))).ShouldBe(12);
            (await api.ScalarAsync<long>("select sum(attendance_minutes) from analytics.participation_youth_day where neighbourhood_id = @h", ("h", hoods[0]))).ShouldBe(720);

            // Seats and the waitlist, today.
            (await api.ScalarAsync<int>("select seats_filled from analytics.seat_utilisation_daily where listing_id = @l order by as_of_date desc limit 1", ("l", listings[0]))).ShouldBe(12);
            (await api.ScalarAsync<int>("select waitlist_depth from analytics.seat_utilisation_daily where listing_id = @l order by as_of_date desc limit 1", ("l", listings[0]))).ShouldBe(2);
            (await api.ScalarAsync<int>(
                "select unfilled_seats from analytics.demand_gap_daily where neighbourhood_id = @h and category_term_id is null and age_band is null order by as_of_date desc limit 1",
                ("h", hoods[0]))).ShouldBe(18);

            // The dashboard: three is hidden; twelve is shown unless complementary suppression took it.
            JsonElement view = await JsonAsync(await organiser.GetAsync(new Uri("api/v1/landscape/dashboard?days=30&by=neighbourhood", UriKind.Relative), Ct));
            JsonElement two = view.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("key").GetString() == hoods[1].ToString());
            two.GetProperty("youthServed").ValueKind.ShouldBe(JsonValueKind.Null);
            two.GetProperty("present").ValueKind.ShouldBe(JsonValueKind.Null);
            two.GetProperty("sessions").GetInt64().ShouldBe(1);
            JsonElement one = view.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("key").GetString() == hoods[0].ToString());
            one.GetProperty("name").GetString().ShouldBe($"Dashboard {letters} one");
            if (one.GetProperty("youthServed").ValueKind != JsonValueKind.Null)
            {
                one.GetProperty("youthServed").GetInt64().ShouldBe(12);
            }

            one.GetProperty("capacity").GetInt64().ShouldBe(30);
            view.GetProperty("suppression").GetProperty("suppressedCells").GetInt32().ShouldBeGreaterThanOrEqualTo(2);
            view.GetProperty("totals").GetProperty("youthServed").GetInt64().ShouldBeGreaterThanOrEqualTo(15);

            // By age band there are no seats, only who came and who's waiting.
            JsonElement byAge = await JsonAsync(await organiser.GetAsync(new Uri("api/v1/landscape/dashboard?days=90&by=age_band", UriKind.Relative), Ct));
            byAge.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("key").GetString()).ShouldContain(AnalyticsAgeBands.FiveToNine);
            byAge.GetProperty("rows").EnumerateArray().ShouldAllBe(r => r.GetProperty("capacity").ValueKind == JsonValueKind.Null);

            await ProblemAsync(await organiser.GetAsync(new Uri("api/v1/landscape/dashboard?days=7", UriKind.Relative), Ct), HttpStatusCode.BadRequest, "dashboard.period");
            await ProblemAsync(await organiser.GetAsync(new Uri("api/v1/landscape/dashboard?by=school", UriKind.Relative), Ct), HttpStatusCode.BadRequest, "dashboard.by");

            // The organisation's own dashboard (D145): by listing, with the titles, small counts hidden too.
            using HttpClient staff = await SignedInAsync($"admin@{api.Data.Organisations.Single(o => o.Id == org).Slug}.example.org");
            JsonElement own = await JsonAsync(await staff.GetAsync(new Uri($"api/v1/org/{org}/dashboard?days=30", UriKind.Relative), Ct));
            own.GetProperty("by").GetString().ShouldBe(AnalyticsDimensions.Listing);
            JsonElement first = own.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("key").GetString() == listings[0].ToString());
            first.GetProperty("name").GetString().ShouldBe("Dashboard program one");
            first.GetProperty("capacity").GetInt64().ShouldBe(30);
            if (first.GetProperty("youthServed").ValueKind != JsonValueKind.Null)
            {
                first.GetProperty("youthServed").GetInt64().ShouldBe(12);
            }

            // Two waiting is under the threshold; the second program's three, likewise.
            first.GetProperty("waitlisted").ValueKind.ShouldBe(JsonValueKind.Null);
            JsonElement second = own.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("key").GetString() == listings[1].ToString());
            (second.GetProperty("youthServed").ValueKind, second.GetProperty("present").ValueKind).ShouldBe((JsonValueKind.Null, JsonValueKind.Null));
            JsonElement ownByAge = await JsonAsync(await staff.GetAsync(new Uri($"api/v1/org/{org}/dashboard?by=age_band", UriKind.Relative), Ct));
            ownByAge.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("key").GetString()).ShouldContain(AnalyticsAgeBands.TenToFourteen);
            await ProblemAsync(await staff.GetAsync(new Uri($"api/v1/org/{org}/dashboard?by=category", UriKind.Relative), Ct), HttpStatusCode.BadRequest, "dashboard.by");

            // A network organiser opens the same view from the county's dashboard (D147).
            JsonElement picked = await JsonAsync(await organiser.GetAsync(new Uri($"api/v1/landscape/dashboard?org={org}", UriKind.Relative), Ct));
            picked.GetProperty("by").GetString().ShouldBe(AnalyticsDimensions.Listing);
            picked.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("key").GetString() == listings[0].ToString())
                .GetProperty("name").GetString().ShouldBe("Dashboard program one");

            // Not another organisation's, and not the county's.
            await ProblemAsync(await staff.GetAsync(new Uri($"api/v1/org/{otherOrg}/dashboard", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "dashboard.forbidden");
            await ProblemAsync(await staff.GetAsync(new Uri("api/v1/landscape/dashboard", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "dashboard.forbidden");

            using HttpClient adult = await SignedInAsync(email);
            await ProblemAsync(await adult.GetAsync(new Uri($"api/v1/org/{org}/dashboard", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "dashboard.forbidden");
            await ProblemAsync(await adult.GetAsync(new Uri("api/v1/landscape/dashboard", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "dashboard.forbidden");
            await ProblemAsync(await adult.PostAsync(new Uri("api/v1/landscape/dashboard/refresh", UriKind.Relative), null, Ct), HttpStatusCode.Forbidden, "dashboard.forbidden");
        }
        finally
        {
            await api.ExecuteAsync(
                """
                delete from analytics.participation_daily where listing_id = any(@l);
                delete from analytics.participation_youth_day where listing_id = any(@l);
                delete from analytics.seat_utilisation_daily where listing_id = any(@l);
                delete from analytics.demand_gap_daily where neighbourhood_id = any(@h);
                delete from attendance.attendance_record where listing_id = any(@l);
                delete from enrollment.enrollment where listing_id = any(@l);
                delete from enrollment.seat_pool where listing_id = any(@l);
                delete from enrollment.family_member where family_profile_id = @p;
                delete from enrollment.family_profile where id = @p;
                delete from opportunity.listing where id = any(@l);
                delete from directory.site where id = any(@s);
                delete from platform.neighbourhood where id = any(@h);
                """,
                ("l", listings), ("h", hoods), ("p", profile), ("s", sites));
        }
    }
}

/// <summary>
/// A civic viewer (D147) reads the county's dashboard, one organisation's within it, supply against
/// need and desert scores, all aggregates, and can't set anything working or load anything.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class CivicViewerApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_civic_viewer_reads_aggregates_and_sets_nothing_working()
    {
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");
        string email = $"civic-{ApiFixture.Letters()}@example.org";
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'civic_viewer';
            """,
            ("u", Guid.NewGuid()), ("t", api.Data.TenantId), ("e", email));
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        using HttpClient civic = ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
        Guid org = api.Data.Organisations.Where(o => o.Status == "approved").OrderBy(o => o.Id).First().Id;

        foreach (string path in new[] { "api/v1/landscape/dashboard", $"api/v1/landscape/dashboard?org={org}", "api/v1/landscape/supply", "api/v1/landscape/deserts" })
        {
            HttpResponseMessage read = await civic.GetAsync(new Uri(path, UriKind.Relative), Ct);
            read.StatusCode.ShouldBe(HttpStatusCode.OK, path);
        }

        async Task RefusedAsync(HttpResponseMessage response, string code)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await response.Content.ReadAsStringAsync(Ct));
            (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);
        }

        await RefusedAsync(await civic.PostAsync(new Uri("api/v1/landscape/dashboard/refresh", UriKind.Relative), null, Ct), "dashboard.forbidden");
        await RefusedAsync(await civic.PostAsync(new Uri("api/v1/landscape/supply/compute", UriKind.Relative), null, Ct), "supply.forbidden");
        await RefusedAsync(await civic.GetAsync(new Uri("api/v1/organiser/census", UriKind.Relative), Ct), "census.forbidden");
        await RefusedAsync(await civic.GetAsync(new Uri("api/v1/organiser/transit", UriKind.Relative), Ct), "transit.forbidden");
        await RefusedAsync(await civic.GetAsync(new Uri($"api/v1/org/{org}/dashboard", UriKind.Relative), Ct), "dashboard.forbidden");
    }
}

/// <summary>The rollup's arithmetic (D144), with no database.</summary>
public sealed class RollupTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    [Theory]
    [InlineData(2019, 12, 2026, 11, 30, "5_9")]
    [InlineData(2016, 12, 2026, 11, 30, "5_9")]
    [InlineData(2016, 11, 2026, 11, 30, "10_14")]
    [InlineData(2009, 1, 2026, 11, 30, "15_17")]
    [InlineData(2008, 11, 2026, 11, 30, "other")]
    [InlineData(2023, 1, 2026, 11, 30, "other")]
    public void Age_bands_from_the_month_of_birth(int year, int month, int y, int m, int d, string band) =>
        AnalyticsAgeBands.On(new DateOnly(year, month, 1), new DateOnly(y, m, d)).ShouldBe(band);

    [Fact]
    public void No_month_of_birth_is_unknown() => AnalyticsAgeBands.On(null, new DateOnly(2026, 11, 30)).ShouldBe("unknown");

    [Fact]
    public void Attendance_becomes_one_line_per_person_listing_and_county_day()
    {
        Guid listing = Guid.NewGuid(), org = Guid.NewGuid(), hood = Guid.NewGuid();
        Guid e1 = Guid.NewGuid(), e2 = Guid.NewGuid(), e3 = Guid.NewGuid();
        Guid m1 = Guid.NewGuid(), m2 = Guid.NewGuid();

        // 23:30 UTC on 1 December is 18:30 on 1 December in New York; 03:00 UTC on 2 December is 22:00 on 1 December.
        DateTimeOffset early = new(2026, 12, 1, 23, 30, 0, TimeSpan.Zero);
        DateTimeOffset late = new(2026, 12, 2, 3, 0, 0, TimeSpan.Zero);
        AttendanceDay[] records =
        [
            new(e1, listing, org, early, "present", 60),
            new(e1, listing, org, late, "late", 30),
            new(e2, listing, org, early, "absent", null),
            new(e2, listing, org, late, "excused", null),
            new(e3, listing, org, early, "unknown", null),
        ];
        Dictionary<Guid, EnrolmentPerson> people = new()
        {
            [e1] = new(e1, m1, new DateOnly(2018, 3, 1)),
            [e2] = new(e2, m2, null),
            [e3] = new(e3, Guid.NewGuid(), null),
        };
        Dictionary<Guid, ListingFacts> about = new() { [listing] = new(listing, org, hood, null, "in_person", true) };

        IReadOnlyList<ParticipationInput> rows = AnalyticsRollup.Participation(records, people, about, Zone);

        // The third only has a record that says nothing, so isn't counted.
        rows.Count.ShouldBe(2);
        ParticipationInput there = rows.Single(r => r.PersonId == m1);
        (there.Day, there.Sessions, there.Present, there.Absent, there.Minutes, there.AgeBand, there.NeighbourhoodId)
            .ShouldBe((new DateOnly(2026, 12, 1), 2, 2, 0, 90, "5_9", (Guid?)hood));
        ParticipationInput away = rows.Single(r => r.PersonId == m2);
        (away.Present, away.Absent, away.AgeBand).ShouldBe((0, 2, "unknown"));
    }

    [Fact]
    public void The_nightly_rollup_is_at_half_past_one()
    {
        RollupJobHandler.NextRun(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), Zone)
            .ShouldBe(new DateTimeOffset(2026, 12, 2, 6, 30, 0, TimeSpan.Zero));
    }
}

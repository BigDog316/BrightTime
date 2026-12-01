using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// Transit timetables from the API (D142). The county's organiser uploads a feed whose one bus
/// runs from beside a neighbourhood's centre to a program site 10 km away: it's listed beside the
/// seed's feed (which has stops but no timetable), the site is 25 minutes away by transit with no
/// change, and its seats count as within reach. Loading the same agency again replaces it; taking
/// it away takes its travel times with it. Something that isn't a zip, an unknown mode and a
/// missing origin are refused, and so is an adult without the permission.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class TransitApiTests(ApiFixture api)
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

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] zip)
    {
        using ByteArrayContent body = new(zip);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        return await client.PostAsync(new Uri("api/v1/organiser/transit", UriKind.Relative), body, Ct);
    }

    private static Uri Travel(Guid hood, string mode = "transit") => new($"api/v1/landscape/supply/travel-time?origin={hood}&mode={mode}", UriKind.Relative);

    [Fact]
    public async Task A_feed_loads_routes_from_a_neighbourhood_and_counts_seats_within_reach()
    {
        RequireDatabase();
        using HttpClient organiser = await SignedInAsync(Organiser);
        Guid tenant = api.Data.TenantId;
        Guid hood = await api.ScalarAsync<Guid>(
            "select id from platform.neighbourhood where tenant_id = @t and kind = 'neighbourhood' and centroid is not null and boundary is not null order by code limit 1", ("t", tenant));
        double x = await api.ScalarAsync<double>("select st_x(centroid::geometry) from platform.neighbourhood where id = @h", ("h", hood));
        double y = await api.ScalarAsync<double>("select st_y(centroid::geometry) from platform.neighbourhood where id = @h", ("h", hood));
        Guid org = await api.ScalarAsync<Guid>("select id from directory.organisation where tenant_id = @t order by id limit 1", ("t", tenant));
        string agency = "Test Transit " + ApiFixture.Letters();

        // A site about 10 km east, with a program for 10 to 14-year-olds meeting soon.
        Guid site = Guid.NewGuid();
        Guid listing = Guid.NewGuid();
        Guid session = Guid.NewGuid();
        await api.ExecuteAsync(
            """
            insert into directory.site (id, tenant_id, org_id, name, location, is_address_public)
            values (@s, @t, @o, 'Transit test site', st_setsrid(st_makepoint(@x, @y), 4326)::geography, true);
            insert into opportunity.listing (id, tenant_id, org_id, kind, slug, title, summary, status, published_at, age_min, age_max,
                                             modality, cost_model, registration_mode, capacity_total)
            values (@l, @t, @o, 'program', @slug, 'Transit test program', 'For counting reach.', 'published', now(), 10, 14, 'in_person', 'free', 'none', 40);
            insert into opportunity.listing_site (listing_id, site_id) values (@l, @s);
            insert into opportunity.listing_session (id, tenant_id, listing_id, timezone, starts_on, start_time, end_time)
            values (@n, @t, @l, 'America/New_York', current_date - 10, '15:00', '16:00');
            insert into opportunity.listing_occurrence (tenant_id, listing_id, session_id, starts_at, ends_at, day_of_week, is_cancelled)
            values (@t, @l, @n, now() + interval '7 days', now() + interval '7 days 1 hour', 1, false);
            """,
            ("s", site), ("t", tenant), ("o", org), ("x", x + 0.12), ("y", y), ("l", listing), ("slug", "transit-test-" + listing.ToString("N")), ("n", session));
        try
        {
            // One bus from beside the centre (about 105 m on foot) straight to the site.
            DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
            byte[] zip = TestGtfs.Zip(agency, [new("A", x + 0.001, y), new("C", x + 0.12, y)],
                [new("T1", ("A", "15:10:00"), ("C", "15:30:00"))], today.AddDays(-30), today.AddDays(300));
            JsonElement loaded = await JsonAsync(await UploadAsync(organiser, zip));
            loaded.GetProperty("agency").GetString().ShouldBe(agency);
            (loaded.GetProperty("stops").GetInt32(), loaded.GetProperty("trips").GetInt32()).ShouldBe((2, 1));
            Guid feed = loaded.GetProperty("id").GetGuid();

            JsonElement feeds = await JsonAsync(await organiser.GetAsync(new Uri("api/v1/organiser/transit", UriKind.Relative), Ct));
            feeds.EnumerateArray().Single(f => f.GetProperty("id").GetGuid() == feed).GetProperty("trips").GetInt32().ShouldBe(1);
            feeds.EnumerateArray().Single(f => f.GetProperty("agency").GetString() == "Kettle County Transit").GetProperty("trips").ValueKind.ShouldBe(JsonValueKind.Null);

            // Leave at 15:05, walk to A by 15:07, the 15:10 bus reaches the site at 15:30.
            JsonElement ride = (await JsonAsync(await organiser.GetAsync(Travel(hood), Ct))).EnumerateArray()
                .Single(t => t.GetProperty("siteId").GetGuid() == site);
            (ride.GetProperty("mode").GetString(), ride.GetProperty("minutes").GetInt32(), ride.GetProperty("transfers").GetInt32()).ShouldBe(("transit", 25, 0));
            ride.GetProperty("site").GetString().ShouldBe("Transit test site");
            (await JsonAsync(await organiser.GetAsync(Travel(hood, "walk"), Ct))).EnumerateArray()
                .ShouldNotContain(t => t.GetProperty("siteId").GetGuid() == site);

            JsonElement row = (await JsonAsync(await organiser.GetAsync(new Uri("api/v1/landscape/supply?ageBand=10_14", UriKind.Relative), Ct)))
                .GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("neighbourhoodId").GetGuid() == hood);
            row.GetProperty("reachableSeats").GetInt32().ShouldBeGreaterThanOrEqualTo(40);

            // The same agency again: the same feed, its stops replaced.
            JsonElement again = await JsonAsync(await UploadAsync(organiser, zip));
            again.GetProperty("id").GetGuid().ShouldBe(feed);
            (await api.ScalarAsync<long>("select count(*) from landscape.transit_stop where feed_id = @f", ("f", feed))).ShouldBe(2);

            // Taken away, with its travel times; then it's gone.
            (await organiser.DeleteAsync(new Uri($"api/v1/organiser/transit/{feed}", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await JsonAsync(await organiser.GetAsync(Travel(hood), Ct))).EnumerateArray().ShouldNotContain(t => t.GetProperty("siteId").GetGuid() == site);
            (await api.ScalarAsync<long>("select count(*) from landscape.transit_stop where feed_id = @f", ("f", feed))).ShouldBe(0);
            await ProblemAsync(await organiser.DeleteAsync(new Uri($"api/v1/organiser/transit/{feed}", UriKind.Relative), Ct), HttpStatusCode.NotFound, "transit.no_feed");

            // Refusals.
            await ProblemAsync(await UploadAsync(organiser, "not a zip"u8.ToArray()), HttpStatusCode.BadRequest, "transit.not_a_zip");
            await ProblemAsync(await organiser.GetAsync(Travel(hood, "bike"), Ct), HttpStatusCode.BadRequest, "transit.mode");
            await ProblemAsync(await organiser.GetAsync(new Uri("api/v1/landscape/supply/travel-time", UriKind.Relative), Ct), HttpStatusCode.BadRequest, "transit.origin");
        }
        finally
        {
            await api.ExecuteAsync(
                """
                delete from landscape.transit_feed where tenant_id = @t and agency_name = @a;
                delete from opportunity.listing where id = @l;
                delete from directory.site where id = @s;
                """,
                ("t", tenant), ("a", agency), ("l", listing), ("s", site));
        }
    }

    [Fact]
    public async Task Without_the_permission_timetables_are_refused()
    {
        RequireDatabase();
        string email = $"transit-adult-{ApiFixture.Letters()}@example.org";
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'adult';
            """,
            ("u", Guid.NewGuid()), ("t", api.Data.TenantId), ("e", email));
        using HttpClient adult = await SignedInAsync(email);
        await ProblemAsync(await adult.GetAsync(new Uri("api/v1/organiser/transit", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "transit.forbidden");
        await ProblemAsync(await UploadAsync(adult, "not a zip"u8.ToArray()), HttpStatusCode.Forbidden, "transit.forbidden");
        await ProblemAsync(await adult.DeleteAsync(new Uri($"api/v1/organiser/transit/{Guid.NewGuid()}", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "transit.forbidden");
        await ProblemAsync(await adult.GetAsync(Travel(Guid.NewGuid()), Ct), HttpStatusCode.Forbidden, "supply.forbidden");
    }
}

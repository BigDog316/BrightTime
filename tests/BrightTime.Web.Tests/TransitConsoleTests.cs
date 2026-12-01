using System.IO.Compression;
using System.Net;
using System.Text;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// Transit timetables in the console (D142). The county's organiser uploads a GTFS zip and is told
/// what was loaded; something that isn't a zip is refused. The page lists it beside the seed's
/// feed, travel times from a neighbourhood are shown on foot and by transit, the supply page has
/// the seats within reach and a link here, and the feed is removed. A provider's admin can't reach
/// the page.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class TransitConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    /// <summary>One bus between two stops, on weekdays from a month ago to a year ahead.</summary>
    private static byte[] Gtfs(string agency, double x, double y)
    {
        DateTime today = DateTime.UtcNow.Date;
        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            ["agency.txt"] = $"agency_id,agency_name,agency_url,agency_timezone\nA1,{agency},https://example.org,America/New_York\n",
            ["stops.txt"] = FormattableString.Invariant($"stop_id,stop_name,stop_lat,stop_lon\nA,First,{y},{x + 0.001}\nC,Last,{y},{x + 0.05}\n"),
            ["calendar.txt"] = $"service_id,monday,tuesday,wednesday,thursday,friday,saturday,sunday,start_date,end_date\nWK,1,1,1,1,1,0,0,{today.AddDays(-30):yyyyMMdd},{today.AddDays(365):yyyyMMdd}\n",
            ["trips.txt"] = "route_id,service_id,trip_id\nR1,WK,T1\n",
            ["stop_times.txt"] = "trip_id,arrival_time,departure_time,stop_id,stop_sequence\nT1,15:10:00,15:10:00,A,1\nT1,15:25:00,15:25:00,C,2\n",
        };
        using MemoryStream buffer = new();
        using (ZipArchive zip = new(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string text) in files)
            {
                using StreamWriter writer = new(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        }

        return buffer.ToArray();
    }

    [Fact]
    public async Task An_organiser_loads_a_timetable_reads_travel_times_and_removes_it()
    {
        RequireDatabase();
        string agency = "Console Transit " + YouthEnrolment.Letters();
        Guid hood = await db.ScalarAsync<Guid>(
            "select id from platform.neighbourhood where tenant_id = @t and kind = 'neighbourhood' and centroid is not null and boundary is not null order by code limit 1",
            ("t", db.Data.TenantId));
        double x = await db.ScalarAsync<double>("select st_x(centroid::geometry) from platform.neighbourhood where id = @h", ("h", hood));
        double y = await db.ScalarAsync<double>("select st_y(centroid::geometry) from platform.neighbourhood where id = @h", ("h", hood));
        try
        {
            using Browser organiser = db.NewBrowser();
            await organiser.SignInAsync(Organiser);
            (await organiser.GetAsync("/organiser/transit")).StatusCode.ShouldBe(HttpStatusCode.OK);
            organiser.Html.ShouldNotContain("transit.");
            Shown(organiser.Html).ShouldContain("Kettle County Transit");

            (await organiser.PostFileAsync("/organiser/transit", "upload", ("file", "feed.zip", Encoding.UTF8.GetBytes("not a zip"), "application/zip")))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            Shown(organiser.Html).ShouldContain("That isn't a zip file, or it's damaged.");

            await organiser.GetAsync("/organiser/transit");
            (await organiser.PostFileAsync("/organiser/transit", "upload", ("file", "feed.zip", Gtfs(agency, x, y), "application/zip")))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            string loaded = Shown(organiser.Html);
            loaded.ShouldContain($"{agency} loaded. Stops: 2; afternoon trips: 1;");
            loaded.ShouldContain(agency);
            Guid feed = await db.ScalarAsync<Guid>("select id from landscape.transit_feed where tenant_id = @t and agency_name = @a", ("t", db.Data.TenantId), ("a", agency));

            // Travel times from a neighbourhood, and the seats within reach on the supply page.
            (await organiser.GetAsync($"/organiser/transit?from={hood}")).StatusCode.ShouldBe(HttpStatusCode.OK);
            string travel = Shown(organiser.Html);
            travel.ShouldContain("Travel times from a neighbourhood");
            travel.ShouldContain("On foot");
            await organiser.GetAsync("/organiser/supply");
            string supply = Shown(organiser.Html);
            supply.ShouldContain("Seats within reach");
            supply.ShouldContain("/organiser/transit");

            // Removed.
            await organiser.GetAsync("/organiser/transit");
            (await organiser.PostAsync("/organiser/transit", "remove-" + feed)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/transit?done=removed");
            await organiser.GetAsync("/organiser/transit?done=removed");
            string removed = Shown(organiser.Html);
            removed.ShouldContain("The timetable has been removed");
            removed.ShouldNotContain(agency);

            // A provider's admin can't reach it.
            using Browser provider = db.NewBrowser();
            await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
            HttpResponseMessage denied = await provider.GetAsync("/organiser/transit");
            denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            denied.Headers.Location!.ToString().ShouldContain("/access-denied");
        }
        finally
        {
            await db.ScalarAsync<long>("with gone as (delete from landscape.transit_feed where tenant_id = @t and agency_name = @a returning 1) select count(*) from gone",
                ("t", db.Data.TenantId), ("a", agency));
        }
    }
}

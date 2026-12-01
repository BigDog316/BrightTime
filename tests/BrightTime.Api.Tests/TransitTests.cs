using System.IO.Compression;
using System.Text;
using BrightTime.Modules.Landscape.Transit;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Tests;

/// <summary>A GTFS zip made in memory for tests: one agency, the stops and trips given, a weekday service.</summary>
internal static class TestGtfs
{
    /// <summary>A stop: id, longitude, latitude.</summary>
    public sealed record Stop(string Id, double Lon, double Lat);

    /// <summary>A trip: id, then (stop id, "HH:MM:SS" or "" to interpolate) in order.</summary>
    public sealed record Trip(string Id, params (string Stop, string Time)[] Calls);

    public static byte[] Zip(string agency, IEnumerable<Stop> stops, IEnumerable<Trip> trips, DateOnly from, DateOnly to,
        string days = "1,1,1,1,1,0,0", string? calendarDates = null, IDictionary<string, string>? replace = null)
    {
        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            ["agency.txt"] = $"agency_id,agency_name,agency_url,agency_timezone\nA1,\"{agency}\",https://example.org,America/New_York\n",
            ["stops.txt"] = "stop_id,stop_name,stop_lat,stop_lon,wheelchair_boarding\n"
                            + string.Concat(stops.Select(s => FormattableString.Invariant($"{s.Id},Stop {s.Id},{s.Lat},{s.Lon},1\n"))),
            ["routes.txt"] = "route_id,agency_id,route_short_name,route_type\nR1,A1,1,3\n",
            ["calendar.txt"] = $"service_id,monday,tuesday,wednesday,thursday,friday,saturday,sunday,start_date,end_date\nWK,{days},{from:yyyyMMdd},{to:yyyyMMdd}\n",
        };
        List<Trip> list = [.. trips];
        files["trips.txt"] = "route_id,service_id,trip_id\n" + string.Concat(list.Select(t => $"R1,WK,{t.Id}\n"));
        StringBuilder times = new("trip_id,arrival_time,departure_time,stop_id,stop_sequence\n");
        foreach (Trip t in list)
        {
            for (int i = 0; i < t.Calls.Length; i++)
            {
                times.Append(FormattableString.Invariant($"{t.Id},{t.Calls[i].Time},{t.Calls[i].Time},{t.Calls[i].Stop},{i + 1}\n"));
            }
        }

        files["stop_times.txt"] = times.ToString();
        if (calendarDates is not null)
        {
            files["calendar_dates.txt"] = "service_id,date,exception_type\n" + calendarDates;
        }

        foreach (KeyValuePair<string, string> r in replace ?? new Dictionary<string, string>())
        {
            if (r.Value.Length == 0)
            {
                files.Remove(r.Key);
            }
            else
            {
                files[r.Key] = r.Value;
            }
        }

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
}

/// <summary>
/// Reading GTFS and routing over it (D142), with no database. A bus from near the origin to a
/// change point and a second bus on to near the site take 37 minutes door to door with one change,
/// leaving at the best moment in the hour; a connection tighter than the minute allowed to change
/// is missed. The busiest coming weekday is chosen, a day taken out by calendar_dates is passed
/// over, missing times are filled in, and a feed with no weekday service, missing files, a stop
/// time at an unknown stop, or something that isn't a zip is refused.
/// </summary>
public sealed class TransitTests
{
    private static readonly DateOnly Tuesday = new(2026, 12, 1);

    // Along a line of latitude near the county: a hundredth of a degree of longitude is about 840 m.
    private static readonly TravelPlace Origin = new(Guid.NewGuid(), -73.800, 41.000);
    private static readonly TravelPlace Site = new(Guid.NewGuid(), -73.601, 41.000);

    private static readonly TestGtfs.Stop[] Stops =
    [
        new("A", -73.799, 41.000),
        new("B", -73.700, 41.000),
        new("C", -73.600, 41.000),
    ];

    private static GtfsFeed Read(byte[] zip, DateOnly? today = null)
    {
        using MemoryStream stream = new(zip);
        Result<GtfsFeed> read = GtfsReader.Read(stream, today ?? Tuesday);
        read.IsSuccess.ShouldBeTrue(read.Error?.Message);
        return read.Value;
    }

    private static string Refusal(byte[] zip)
    {
        using MemoryStream stream = new(zip);
        Result<GtfsFeed> read = GtfsReader.Read(stream, Tuesday);
        read.IsSuccess.ShouldBeFalse();
        return read.Error!.Code + ": " + read.Error.Message;
    }

    private static byte[] TwoBuses(string secondDeparts) => TestGtfs.Zip("Test Transit", Stops,
    [
        new("T0", ("A", "14:00:00"), ("B", "14:15:00")),
        new("T1", ("A", "15:10:00"), ("B", "15:25:00")),
        new("T2", ("B", secondDeparts), ("C", "15:40:00")),
    ], Tuesday.AddDays(-30), Tuesday.AddDays(300));

    [Fact]
    public void Two_buses_with_a_change_take_37_minutes_door_to_door()
    {
        GtfsFeed feed = Read(TwoBuses("15:28:00"));
        feed.AgencyName.ShouldBe("Test Transit");
        feed.ServiceDate.ShouldBe(Tuesday);
        feed.Stops.Count.ShouldBe(3);

        // The morning trip doesn't touch the afternoon, so isn't kept.
        feed.Timetable.Trips.Count.ShouldBe(2);
        TransitTimetable again = TransitTimetable.FromBytes(feed.Timetable.ToBytes());
        again.Trips.Select(t => t.Departures[0]).ShouldBe(feed.Timetable.Trips.Select(t => t.Departures[0]));

        // Leave at 15:05, walk 79 s to A, ride to B by 15:25, change to leave at 15:28, reach C at
        // 15:40, walk 79 s: 36 min 18 s, so 37. Too far to walk at all.
        TransitNetwork network = TransitNetwork.Build([again]);
        IReadOnlyList<TravelTime> times = TravelTimes.Compute(network, [Origin], [Site]);
        times.ShouldHaveSingleItem().ShouldBe(new TravelTime(Origin.Id, Site.Id, TravelTimes.Transit, 37, 1));
    }

    [Fact]
    public void A_change_tighter_than_a_minute_is_missed()
    {
        GtfsFeed feed = Read(TwoBuses("15:25:30"));
        TravelTimes.Compute(TransitNetwork.Build([feed.Timetable]), [Origin], [Site]).ShouldBeEmpty();
    }

    [Fact]
    public void Walking_alone_is_kept_up_to_90_minutes_and_with_no_timetable()
    {
        TravelPlace near = new(Guid.NewGuid(), -73.790, 41.000);
        TravelPlace far = new(Guid.NewGuid(), -73.700, 41.000);
        IReadOnlyList<TravelTime> times = TravelTimes.Compute(null, [Origin], [near, far]);

        // About 840 m, a quarter more for streets, at 80 m a minute.
        TravelTime walk = times.ShouldHaveSingleItem();
        (walk.SiteId, walk.Mode, walk.Transfers).ShouldBe((near.Id, TravelTimes.Walk, (int?)null));
        walk.Minutes.ShouldBeInRange(13, 14);
    }

    [Fact]
    public void The_busiest_coming_weekday_is_chosen_and_missing_times_are_filled_in()
    {
        // Tuesday is taken out; Wednesday is next. The middle stop has no time of its own.
        byte[] zip = TestGtfs.Zip("Test Transit", Stops,
            [new("T1", ("A", "15:00:00"), ("B", ""), ("C", "15:20:00"))],
            Tuesday.AddDays(-30), Tuesday.AddDays(300), calendarDates: $"WK,{Tuesday:yyyyMMdd},2\n");
        GtfsFeed feed = Read(zip);
        feed.ServiceDate.ShouldBe(Tuesday.AddDays(1));
        TripTimes trip = feed.Timetable.Trips.ShouldHaveSingleItem();
        trip.Arrivals.ShouldBe([15 * 3600, (15 * 3600) + 600, (15 * 3600) + 1200]);
        (feed.ValidFrom, feed.ValidTo).ShouldBe((Tuesday.AddDays(-30), Tuesday.AddDays(300)));
    }

    [Fact]
    public void Feeds_that_cannot_be_routed_are_refused()
    {
        Refusal(Encoding.UTF8.GetBytes("not a zip")).ShouldStartWith("transit.not_a_zip");

        // Saturdays only.
        Refusal(TestGtfs.Zip("Test Transit", Stops, [new("T1", ("A", "15:00:00"), ("B", "15:10:00"))], Tuesday, Tuesday.AddDays(60), days: "0,0,0,0,0,1,0"))
            .ShouldStartWith("transit.no_service");

        // Already over.
        Refusal(TestGtfs.Zip("Test Transit", Stops, [new("T1", ("A", "15:00:00"), ("B", "15:10:00"))], Tuesday.AddDays(-60), Tuesday.AddDays(-1)))
            .ShouldStartWith("transit.no_service");

        Refusal(TestGtfs.Zip("Test Transit", Stops, [new("T1", ("A", "15:00:00"), ("B", "15:10:00"))], Tuesday, Tuesday.AddDays(60),
                replace: new Dictionary<string, string> { ["stop_times.txt"] = "" }))
            .ShouldStartWith("transit.gtfs_files");

        Refusal(TestGtfs.Zip("Test Transit", Stops, [new("T1", ("A", "15:00:00"), ("Z", "15:10:00"))], Tuesday, Tuesday.AddDays(60)))
            .ShouldBe("transit.gtfs_invalid: stop_times.txt, line 3: a stop time names a stop that isn't a boardable stop in stops.txt.");

        Refusal(TestGtfs.Zip("Test Transit", Stops, [new("T1", ("A", "3pm"), ("B", "15:10:00"))], Tuesday, Tuesday.AddDays(60)))
            .ShouldBe("transit.gtfs_invalid: stop_times.txt, line 2: arrival_time isn't a time (HH:MM:SS).");
    }

    [Fact]
    public void The_csv_reader_takes_quotes_and_line_endings()
    {
        using StringReader reader = new("a,\"b, \"\"c\"\"\"\r\n\r\nd,e\n,\n");
        GtfsCsv.Records(reader).ToList().ShouldBe([["a", "b, \"c\""], ["d", "e"], ["", ""]]);
    }
}

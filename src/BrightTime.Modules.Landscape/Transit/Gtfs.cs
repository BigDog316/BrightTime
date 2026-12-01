using System.Globalization;
using System.IO.Compression;
using System.Text;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Modules.Landscape.Transit;

/// <summary>A stop as the county's map lists it: its GTFS id, name, place, and step-free boarding if the feed says.</summary>
public sealed record GtfsStop(string GtfsId, string Name, double Longitude, double Latitude, bool? WheelchairBoarding);

/// <summary>One trip's stops (by position in <see cref="TransitTimetable.Stops"/>) and times, in seconds after the service day's midnight.</summary>
public sealed record TripTimes(int[] Stops, int[] Arrivals, int[] Departures);

/// <summary>
/// What the router needs of a feed (D142): its stops' places, by position, and the trips running
/// on its service day in the afternoon. Kept gzipped on <c>transit_feed.timetable</c>.
/// </summary>
public sealed record TransitTimetable(IReadOnlyList<(double Longitude, double Latitude)> Stops, IReadOnlyList<TripTimes> Trips)
{
    private const byte Version = 1;

    public byte[] ToBytes()
    {
        using MemoryStream buffer = new();
        using (GZipStream zip = new(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        using (BinaryWriter writer = new(zip))
        {
            writer.Write(Version);
            writer.Write(Stops.Count);
            foreach ((double lon, double lat) in Stops)
            {
                writer.Write(lon);
                writer.Write(lat);
            }

            writer.Write(Trips.Count);
            foreach (TripTimes trip in Trips)
            {
                writer.Write(trip.Stops.Length);
                for (int i = 0; i < trip.Stops.Length; i++)
                {
                    writer.Write(trip.Stops[i]);
                    writer.Write(trip.Arrivals[i]);
                    writer.Write(trip.Departures[i]);
                }
            }
        }

        return buffer.ToArray();
    }

    public static TransitTimetable FromBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using MemoryStream buffer = new(bytes);
        using GZipStream zip = new(buffer, CompressionMode.Decompress);
        using BinaryReader reader = new(zip);
        if (reader.ReadByte() != Version)
        {
            throw new InvalidDataException("Not a timetable this version can read.");
        }

        int stopCount = reader.ReadInt32();
        List<(double, double)> stops = new(stopCount);
        for (int i = 0; i < stopCount; i++)
        {
            stops.Add((reader.ReadDouble(), reader.ReadDouble()));
        }

        int tripCount = reader.ReadInt32();
        List<TripTimes> trips = new(tripCount);
        for (int t = 0; t < tripCount; t++)
        {
            int n = reader.ReadInt32();
            int[] s = new int[n], a = new int[n], d = new int[n];
            for (int i = 0; i < n; i++)
            {
                s[i] = reader.ReadInt32();
                a[i] = reader.ReadInt32();
                d[i] = reader.ReadInt32();
            }

            trips.Add(new TripTimes(s, a, d));
        }

        return new TransitTimetable(stops, trips);
    }
}

/// <summary>A GTFS feed read for the landscape: its agency, stops, dates, the weekday chosen, and the afternoon's timetable.</summary>
public sealed record GtfsFeed(
    string AgencyName, IReadOnlyList<GtfsStop> Stops, DateOnly? ValidFrom, DateOnly? ValidTo, DateOnly ServiceDate,
    TransitTimetable Timetable, int TripsRunning);

/// <summary>
/// Reads a GTFS zip (D142): <c>agency.txt</c>, <c>stops.txt</c>, <c>trips.txt</c>,
/// <c>stop_times.txt</c>, and <c>calendar.txt</c> or <c>calendar_dates.txt</c>. It picks the
/// weekday in the next two weeks with the most trips, and keeps the trips running on it that
/// touch the afternoon window, so the stored timetable is a small fraction of the feed.
/// </summary>
/// <remarks>
/// <c>frequencies.txt</c> isn't read: a feed that only gives headways has trips without the times
/// the router needs, and is refused as having no service. Times missing between timepoints are
/// interpolated by position. A line that isn't valid GTFS refuses the whole feed, naming the file
/// and line, rather than routing on a timetable with holes in it.
/// </remarks>
public static class GtfsReader
{
    /// <summary>The afternoon kept: trips with a time from 14:30 to 17:30 (departures 15:00 to 16:00, 45 minutes and more).</summary>
    public const int KeepFrom = (14 * 3600) + 1800;

    public const int KeepTo = (17 * 3600) + 1800;

    public const int MaxStops = 20_000;

    public const int MaxTrips = 200_000;

    /// <summary>The most a single file in the zip may unpack to.</summary>
    public const long MaxUnpackedBytes = 400L * 1024 * 1024;

    /// <summary>How far ahead a weekday with service is looked for.</summary>
    public const int LookAheadDays = 14;

    private static readonly string[] Needed = ["agency.txt", "stops.txt", "trips.txt", "stop_times.txt"];

    public static Result<GtfsFeed> Read(Stream zip, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(zip);
        using ZipArchive? archive = Open(zip);
        if (archive is null)
        {
            return Fail("transit.not_a_zip", "That isn't a zip file.");
        }

        {
            Dictionary<string, ZipArchiveEntry> files = archive.Entries
                .Where(e => !e.FullName.EndsWith('/'))
                .GroupBy(e => e.Name.ToLowerInvariant(), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            if (!Needed.All(files.ContainsKey) || !(files.ContainsKey("calendar.txt") || files.ContainsKey("calendar_dates.txt")))
            {
                return Fail("transit.gtfs_files", "The zip needs agency.txt, stops.txt, trips.txt, stop_times.txt, and calendar.txt or calendar_dates.txt.");
            }

            try
            {
                return ReadFiles(files, today);
            }
            catch (GtfsProblem problem)
            {
                return Fail(problem.Code, problem.Message);
            }
            catch (InvalidDataException)
            {
                return Fail("transit.not_a_zip", "The zip is damaged.");
            }
        }
    }

    private static Result<GtfsFeed> ReadFiles(Dictionary<string, ZipArchiveEntry> files, DateOnly today)
    {
        string agency = Rows(files["agency.txt"]).Select(r => r.Get("agency_name")).FirstOrDefault(n => n is { Length: > 0 })
            ?? throw new GtfsProblem("transit.gtfs_invalid", "agency.txt names no agency.");

        // Stops that can be boarded: location_type 0 or empty, with a place.
        List<GtfsStop> stops = [];
        Dictionary<string, int> stopIndex = new(StringComparer.Ordinal);
        foreach (GtfsRow row in Rows(files["stops.txt"]))
        {
            if (row.Get("location_type") is { Length: > 0 } type && type != "0")
            {
                continue;
            }

            string id = row.Require("stop_id");
            if (!double.TryParse(row.Get("stop_lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
                || !double.TryParse(row.Get("stop_lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
                || lat is < -90 or > 90 || lon is < -180 or > 180)
            {
                throw row.Problem("a stop needs a latitude and longitude");
            }

            if (!stopIndex.TryAdd(id, stops.Count))
            {
                throw row.Problem("a stop id is used twice");
            }

            if (stops.Count >= MaxStops)
            {
                throw new GtfsProblem("transit.too_big", $"Up to {MaxStops} stops.");
            }

            bool? stepFree = row.Get("wheelchair_boarding") switch { "1" => true, "2" => false, _ => null };
            stops.Add(new GtfsStop(id, row.Get("stop_name") is { Length: > 0 } n ? n : id, lon, lat, stepFree));
        }

        // Which services run on which days.
        Dictionary<string, (bool[] Days, DateOnly From, DateOnly To)> calendar = new(StringComparer.Ordinal);
        if (files.TryGetValue("calendar.txt", out ZipArchiveEntry? cal))
        {
            string[] dayColumns = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];
            foreach (GtfsRow row in Rows(cal))
            {
                bool[] days = [.. dayColumns.Select(d => row.Get(d) == "1")];
                calendar[row.Require("service_id")] = (days, row.Date("start_date"), row.Date("end_date"));
            }
        }

        Dictionary<(string, DateOnly), bool> exceptions = [];
        if (files.TryGetValue("calendar_dates.txt", out ZipArchiveEntry? dates))
        {
            foreach (GtfsRow row in Rows(dates))
            {
                exceptions[(row.Require("service_id"), row.Date("date"))] = row.Require("exception_type") == "1";
            }
        }

        bool Runs(string service, DateOnly day)
        {
            if (exceptions.TryGetValue((service, day), out bool added))
            {
                return added;
            }

            return calendar.TryGetValue(service, out var c) && c.Days[(int)day.DayOfWeek] && day >= c.From && day <= c.To;
        }

        Dictionary<string, string> tripService = new(StringComparer.Ordinal);
        foreach (GtfsRow row in Rows(files["trips.txt"]))
        {
            tripService[row.Require("trip_id")] = row.Require("service_id");
        }

        // The weekday ahead with the most trips.
        Dictionary<string, int> tripsPerService = tripService.Values.GroupBy(s => s, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        DateOnly? chosen = null;
        int most = 0;
        for (int i = 0; i < LookAheadDays; i++)
        {
            DateOnly day = today.AddDays(i);
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            int count = tripsPerService.Where(s => Runs(s.Key, day)).Sum(s => s.Value);
            if (count > most)
            {
                most = count;
                chosen = day;
            }
        }

        if (chosen is not { } serviceDate)
        {
            throw new GtfsProblem("transit.no_service", $"The feed has no weekday service in the next {LookAheadDays} days.");
        }

        HashSet<string> running = [.. tripService.Where(t => Runs(t.Value, serviceDate)).Select(t => t.Key)];
        Dictionary<string, List<(int Sequence, int Stop, int? Arrival, int? Departure)>> times = new(StringComparer.Ordinal);
        foreach (GtfsRow row in Rows(files["stop_times.txt"]))
        {
            string trip = row.Require("trip_id");
            if (!running.Contains(trip))
            {
                continue;
            }

            if (!stopIndex.TryGetValue(row.Require("stop_id"), out int stop))
            {
                throw row.Problem("a stop time names a stop that isn't a boardable stop in stops.txt");
            }

            if (!int.TryParse(row.Require("stop_sequence"), NumberStyles.None, CultureInfo.InvariantCulture, out int sequence))
            {
                throw row.Problem("stop_sequence isn't a whole number");
            }

            int? arrival = row.Time("arrival_time");
            int? departure = row.Time("departure_time");
            if (!times.TryGetValue(trip, out var list))
            {
                if (times.Count >= MaxTrips)
                {
                    throw new GtfsProblem("transit.too_big", $"Up to {MaxTrips} trips a day.");
                }

                times[trip] = list = [];
            }

            list.Add((sequence, stop, arrival ?? departure, departure ?? arrival));
        }

        List<TripTimes> trips = [];
        foreach (List<(int Sequence, int Stop, int? Arrival, int? Departure)> list in times.Values)
        {
            if (Interpolate(list) is { } trip && trip.Stops.Length >= 2
                && trip.Departures[0] <= KeepTo && trip.Arrivals[^1] >= KeepFrom)
            {
                trips.Add(trip);
            }
        }

        DateOnly? from = calendar.Count > 0 ? calendar.Values.Min(c => c.From) : exceptions.Count > 0 ? exceptions.Keys.Min(k => k.Item2) : null;
        DateOnly? to = calendar.Count > 0 ? calendar.Values.Max(c => c.To) : exceptions.Count > 0 ? exceptions.Keys.Max(k => k.Item2) : null;
        TransitTimetable timetable = new([.. stops.Select(s => (s.Longitude, s.Latitude))], trips);
        return Result<GtfsFeed>.Success(new GtfsFeed(agency, stops, from, to, serviceDate, timetable, running.Count));
    }

    /// <summary>A trip in stop order, its missing times filled in by position between those it has; null when it has none at either end.</summary>
    private static TripTimes? Interpolate(List<(int Sequence, int Stop, int? Arrival, int? Departure)> list)
    {
        list.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
        int n = list.Count;
        if (n == 0 || list[0].Departure is null || list[^1].Arrival is null)
        {
            return null;
        }

        int[] stops = new int[n], arrivals = new int[n], departures = new int[n];
        int last = 0;
        for (int i = 0; i < n; i++)
        {
            stops[i] = list[i].Stop;
            if (list[i].Arrival is { } a && list[i].Departure is { } d)
            {
                // Fill the gap since the last timed stop, evenly by position.
                for (int j = last + 1; j < i; j++)
                {
                    int at = departures[last] + (int)((long)(a - departures[last]) * (j - last) / (i - last));
                    arrivals[j] = departures[j] = at;
                }

                arrivals[i] = a;
                departures[i] = Math.Max(a, d);
                last = i;
            }
        }

        return new TripTimes(stops, arrivals, departures);
    }

    private static ZipArchive? Open(Stream zip)
    {
        try
        {
            return new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static Result<GtfsFeed> Fail(string code, string message) => Result<GtfsFeed>.Failure(Error.Validation(code, message));

    private static IEnumerable<GtfsRow> Rows(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxUnpackedBytes)
        {
            throw new GtfsProblem("transit.too_big", $"{entry.Name} is too large.");
        }

        using Stream stream = entry.Open();
        using StreamReader reader = new(new CappedStream(stream, MaxUnpackedBytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        Dictionary<string, int>? header = null;
        int line = 0;
        foreach (string[] record in GtfsCsv.Records(reader))
        {
            line++;
            if (header is null)
            {
                header = record.Select((h, i) => (Name: h.Trim().TrimStart('﻿').ToLowerInvariant(), i))
                    .GroupBy(h => h.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
                continue;
            }

            yield return new GtfsRow(entry.Name, line, header, record);
        }
    }

    /// <summary>One line of a GTFS file, by column name.</summary>
    private sealed class GtfsRow(string file, int line, Dictionary<string, int> header, string[] values)
    {
        public string? Get(string column) =>
            header.TryGetValue(column, out int at) && at < values.Length && values[at].Trim() is { Length: > 0 } v ? v : null;

        public string Require(string column) => Get(column) ?? throw Problem($"{column} is missing");

        public DateOnly Date(string column) =>
            DateOnly.TryParseExact(Require(column), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d)
                ? d
                : throw Problem($"{column} isn't a date (YYYYMMDD)");

        /// <summary>H:MM:SS or HH:MM:SS, past 24 for trips after midnight; null when empty.</summary>
        public int? Time(string column)
        {
            if (Get(column) is not { } text)
            {
                return null;
            }

            string[] parts = text.Split(':');
            if (parts.Length == 3
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int h)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m)
                && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int s)
                && h < 48 && m < 60 && s < 60)
            {
                return (h * 3600) + (m * 60) + s;
            }

            throw Problem($"{column} isn't a time (HH:MM:SS)");
        }

        public GtfsProblem Problem(string what) => new("transit.gtfs_invalid", $"{file}, line {line}: {what}.");
    }
}

/// <summary>Why a feed was refused, as it was being read; caught and turned into a refusal before it leaves the reader.</summary>
#pragma warning disable CA1064 // Internal to the reader's flow, never seen outside the assembly.
internal sealed class GtfsProblem : Exception
#pragma warning restore CA1064
{
    public GtfsProblem()
        : this("transit.gtfs_invalid", "The feed isn't valid GTFS.")
    {
    }

    public GtfsProblem(string message)
        : this("transit.gtfs_invalid", message)
    {
    }

    public GtfsProblem(string message, Exception innerException)
        : base(message, innerException) => Code = "transit.gtfs_invalid";

    public GtfsProblem(string code, string message)
        : base(message) => Code = code;

    public string Code { get; }
}

/// <summary>An RFC 4180 reader that yields one record at a time, so a large stop_times.txt is never held whole.</summary>
public static class GtfsCsv
{
    public static IEnumerable<string[]> Records(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        List<string> fields = [];
        StringBuilder field = new();
        bool quoted = false;
        bool any = false;
        int c;
        while ((c = reader.Read()) != -1)
        {
            char ch = (char)c;
            if (quoted)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        reader.Read();
                        field.Append('"');
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            switch (ch)
            {
                case '"':
                    quoted = true;
                    any = true;
                    break;
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    any = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    fields.Add(field.ToString());
                    field.Clear();
                    if (any || fields.Exists(f => f.Length > 0))
                    {
                        yield return [.. fields];
                    }

                    fields.Clear();
                    any = false;
                    break;
                default:
                    field.Append(ch);
                    any = true;
                    break;
            }
        }

        if (any || field.Length > 0)
        {
            fields.Add(field.ToString());
            yield return [.. fields];
        }
    }
}

/// <summary>A read-only stream that refuses to give more than a set number of bytes: a zip that claims small and unpacks huge stops here.</summary>
internal sealed class CappedStream(Stream inner, long cap) : Stream
{
    private long _read;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int n = inner.Read(buffer, offset, count);
        _read += n;
        return _read > cap ? throw new GtfsProblem("transit.too_big", "A file in the zip unpacks too large.") : n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

namespace BrightTime.Modules.Landscape.Transit;

/// <summary>
/// Walking (D142): straight-line distance stretched by a detour factor for streets, at 4.8 km/h.
/// Crude beside a street network, but the same for every neighbourhood, and published.
/// </summary>
public static class Walking
{
    public const double MetresPerSecond = 4.8 * 1000 / 3600;

    /// <summary>How much longer a walk on streets is than the straight line, on average.</summary>
    public const double Detour = 1.25;

    /// <summary>The longest walk to a stop, or from one to a site.</summary>
    public const double MaxAccessMetres = 800;

    /// <summary>The longest walk between stops to change.</summary>
    public const double MaxTransferMetres = 400;

    /// <summary>Metres between two points on the earth, by the haversine.</summary>
    public static double Metres(double lon1, double lat1, double lon2, double lat2)
    {
        const double R = 6_371_000;
        double dLat = (lat2 - lat1) * Math.PI / 180;
        double dLon = (lon2 - lon1) * Math.PI / 180;
        double a = (Math.Sin(dLat / 2) * Math.Sin(dLat / 2))
                   + (Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2));
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>The walking distance, detour included.</summary>
    public static double WalkMetres(double lon1, double lat1, double lon2, double lat2) => Metres(lon1, lat1, lon2, lat2) * Detour;

    public static int Seconds(double walkMetres) => (int)Math.Ceiling(walkMetres / MetresPerSecond);
}

/// <summary>The quickest a place was reached: door to door, and with how many changes (null on foot).</summary>
public readonly record struct Reached(int Seconds, int? Transfers);

/// <summary>
/// The county's buses as a RAPTOR network (D142): trips grouped into patterns by the stops they
/// call at, each stop's patterns, and the short walks between stops to change.
/// </summary>
public sealed class TransitNetwork
{
    private TransitNetwork(double[] lon, double[] lat, List<Pattern> patterns, List<(int Pattern, int Index)>[] stopPatterns, List<(int To, int Seconds)>[] transfers)
    {
        Longitudes = lon;
        Latitudes = lat;
        Patterns = patterns;
        StopPatterns = stopPatterns;
        Transfers = transfers;
    }

    internal double[] Longitudes { get; }

    internal double[] Latitudes { get; }

    internal List<Pattern> Patterns { get; }

    internal List<(int Pattern, int Index)>[] StopPatterns { get; }

    internal List<(int To, int Seconds)>[] Transfers { get; }

    public int StopCount => Longitudes.Length;

    /// <summary>One network from every feed's timetable; a stop near another feed's can be changed at on foot.</summary>
    public static TransitNetwork Build(IEnumerable<TransitTimetable> timetables)
    {
        ArgumentNullException.ThrowIfNull(timetables);
        List<double> lon = [];
        List<double> lat = [];
        Dictionary<string, Pattern> byStops = new(StringComparer.Ordinal);
        foreach (TransitTimetable t in timetables)
        {
            int offset = lon.Count;
            foreach ((double x, double y) in t.Stops)
            {
                lon.Add(x);
                lat.Add(y);
            }

            foreach (TripTimes trip in t.Trips)
            {
                int[] stops = [.. trip.Stops.Select(s => s + offset)];
                string key = string.Join(',', stops);
                if (!byStops.TryGetValue(key, out Pattern? pattern))
                {
                    byStops[key] = pattern = new Pattern(stops);
                }

                pattern.Trips.Add((trip.Arrivals, trip.Departures));
            }
        }

        List<Pattern> patterns = [.. byStops.Values];
        List<(int, int)>[] stopPatterns = [.. Enumerable.Range(0, lon.Count).Select(_ => new List<(int, int)>())];
        for (int p = 0; p < patterns.Count; p++)
        {
            patterns[p].Trips.Sort((a, b) => a.Departures[0].CompareTo(b.Departures[0]));
            for (int i = 0; i < patterns[p].Stops.Length; i++)
            {
                stopPatterns[patterns[p].Stops[i]].Add((p, i));
            }
        }

        // Walks between stops to change; a degree of latitude is about 111 km, so a box check first.
        List<(int, int)>[] transfers = [.. Enumerable.Range(0, lon.Count).Select(_ => new List<(int, int)>())];
        double box = Walking.MaxTransferMetres / 111_000;
        int[] order = [.. Enumerable.Range(0, lon.Count).OrderBy(i => lat[i])];
        for (int a = 0; a < order.Length; a++)
        {
            int i = order[a];
            for (int b = a + 1; b < order.Length && lat[order[b]] - lat[i] <= box; b++)
            {
                int j = order[b];
                double walk = Walking.WalkMetres(lon[i], lat[i], lon[j], lat[j]);
                if (walk <= Walking.MaxTransferMetres)
                {
                    int seconds = Walking.Seconds(walk);
                    transfers[i].Add((j, seconds));
                    transfers[j].Add((i, seconds));
                }
            }
        }

        return new TransitNetwork([.. lon], [.. lat], patterns, stopPatterns, transfers);
    }

    /// <summary>The stops within a walk of a place, and how long the walk takes.</summary>
    public IReadOnlyList<(int Stop, int Seconds)> StopsNear(double longitude, double latitude)
    {
        List<(int, int)> near = [];
        for (int s = 0; s < Longitudes.Length; s++)
        {
            double walk = Walking.WalkMetres(longitude, latitude, Longitudes[s], Latitudes[s]);
            if (walk <= Walking.MaxAccessMetres)
            {
                near.Add((s, Walking.Seconds(walk)));
            }
        }

        return near;
    }

    internal sealed class Pattern(int[] stops)
    {
        public int[] Stops { get; } = stops;

        public List<(int[] Arrivals, int[] Departures)> Trips { get; } = [];
    }
}

/// <summary>
/// Round-based public transit routing (RAPTOR; Delling, Pajor and Werneck, 2012) from one place to
/// many (D142). Each round rides one more vehicle: walk to stops near the origin, ride, change on
/// foot, ride again, up to <see cref="MaxRides"/>, then walk to each destination. Run for every
/// departure in a window and keep, per destination, the shortest door-to-door time.
/// </summary>
public static class Raptor
{
    /// <summary>Up to two changes.</summary>
    public const int MaxRides = 3;

    /// <summary>The time allowed to change vehicles, on top of any walk.</summary>
    public const int ChangeSeconds = 60;

    private const int Never = int.MaxValue / 2;

    /// <summary>
    /// The quickest transit journey from <paramref name="access"/> (stops near the origin, with the
    /// walk to each) to each destination (stops near it, with the walk from each), over every
    /// departure in <paramref name="departures"/>. Destinations reached only on foot are left out:
    /// walking is worked out separately.
    /// </summary>
    public static Dictionary<int, Reached> Quickest(
        TransitNetwork network, IReadOnlyList<(int Stop, int Seconds)> access,
        IReadOnlyList<IReadOnlyList<(int Stop, int Seconds)>> egress, IEnumerable<int> departures)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(egress);
        ArgumentNullException.ThrowIfNull(departures);
        Dictionary<int, Reached> best = [];
        if (access.Count == 0)
        {
            return best;
        }

        foreach (int departure in departures)
        {
            (int[] arrival, int[] rides) = Run(network, access, departure);
            for (int d = 0; d < egress.Count; d++)
            {
                foreach ((int stop, int walk) in egress[d])
                {
                    if (rides[stop] == 0 || arrival[stop] >= Never)
                    {
                        continue;
                    }

                    int seconds = arrival[stop] + walk - departure;
                    if (!best.TryGetValue(d, out Reached r) || seconds < r.Seconds)
                    {
                        best[d] = new Reached(seconds, rides[stop] - 1);
                    }
                }
            }
        }

        return best;
    }

    /// <summary>The earliest arrival at each stop leaving at <paramref name="departure"/>, and how many rides it took (0: walked there).</summary>
    private static (int[] Arrival, int[] Rides) Run(TransitNetwork network, IReadOnlyList<(int Stop, int Seconds)> access, int departure)
    {
        int n = network.StopCount;
        int[] best = new int[n];
        int[] rides = new int[n];
        int[] previous = new int[n];
        Array.Fill(best, Never);
        Array.Fill(previous, Never);
        HashSet<int> marked = [];
        foreach ((int stop, int walk) in access)
        {
            int at = departure + walk;
            if (at < previous[stop])
            {
                previous[stop] = best[stop] = at;
                marked.Add(stop);
            }
        }

        for (int k = 1; k <= MaxRides && marked.Count > 0; k++)
        {
            int[] current = (int[])previous.Clone();

            // Each pattern serving a marked stop, from the earliest such stop along it.
            Dictionary<int, int> queue = [];
            foreach (int stop in marked)
            {
                foreach ((int p, int i) in network.StopPatterns[stop])
                {
                    if (!queue.TryGetValue(p, out int at) || i < at)
                    {
                        queue[p] = i;
                    }
                }
            }

            HashSet<int> improved = [];
            int change = k > 1 ? ChangeSeconds : 0;
            foreach ((int p, int from) in queue)
            {
                TransitNetwork.Pattern pattern = network.Patterns[p];
                int trip = -1;
                for (int i = from; i < pattern.Stops.Length; i++)
                {
                    int stop = pattern.Stops[i];
                    if (trip >= 0)
                    {
                        int arrive = pattern.Trips[trip].Arrivals[i];
                        if (arrive < best[stop])
                        {
                            current[stop] = best[stop] = arrive;
                            rides[stop] = k;
                            improved.Add(stop);
                        }
                    }

                    // Board here: the earliest trip leaving after we can be on the platform.
                    if (previous[stop] < Never)
                    {
                        int ready = previous[stop] + change;
                        if (trip < 0 || ready < pattern.Trips[trip].Departures[i])
                        {
                            for (int t = 0; t < (trip < 0 ? pattern.Trips.Count : trip); t++)
                            {
                                if (pattern.Trips[t].Departures[i] >= ready)
                                {
                                    trip = t;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            // Changes on foot from the stops just reached.
            foreach (int stop in improved.ToList())
            {
                foreach ((int to, int walk) in network.Transfers[stop])
                {
                    int at = current[stop] + walk;
                    if (at < best[to])
                    {
                        current[to] = best[to] = at;
                        rides[to] = k;
                        improved.Add(to);
                    }
                }
            }

            previous = current;
            marked = improved;
        }

        return (best, rides);
    }
}

namespace BrightTime.Modules.Landscape.Transit;

/// <summary>A place travel is worked out from or to: a neighbourhood's centre, or a site.</summary>
public sealed record TravelPlace(Guid Id, double Longitude, double Latitude);

/// <summary>One <c>travel_time</c> row: from a neighbourhood's centre to a site, on foot or by transit.</summary>
public sealed record TravelTime(Guid OriginId, Guid SiteId, string Mode, int Minutes, int? Transfers);

/// <summary>
/// Travel times from each neighbourhood's centre to each program site (D142), leaving between 3
/// and 4 pm on a weekday: on foot, and by transit where the county has loaded a timetable. A site
/// is reachable when either takes at most <see cref="ReachMinutes"/>.
/// </summary>
public static class TravelTimes
{
    public const string Band = "weekday_pm";

    public const string Walk = "walk";

    public const string Transit = "transit";

    /// <summary>Door to door, the most a site can take to count as reachable.</summary>
    public const int ReachMinutes = 45;

    /// <summary>Longer journeys aren't kept.</summary>
    public const int MaxStoredMinutes = 90;

    public const int FirstDeparture = 15 * 3600;

    public const int LastDeparture = 16 * 3600;

    public const int DepartureStep = 5 * 60;

    /// <summary>Every five minutes from 3 to 4 pm, each run separately: the best is kept.</summary>
    public static IEnumerable<int> Departures()
    {
        for (int t = FirstDeparture; t <= LastDeparture; t += DepartureStep)
        {
            yield return t;
        }
    }

    public static IReadOnlyList<TravelTime> Compute(TransitNetwork? network, IReadOnlyList<TravelPlace> origins, IReadOnlyList<TravelPlace> sites)
    {
        ArgumentNullException.ThrowIfNull(origins);
        ArgumentNullException.ThrowIfNull(sites);
        List<TravelTime> rows = [];
        List<IReadOnlyList<(int Stop, int Seconds)>> egress = network is null ? [] : [.. sites.Select(s => network.StopsNear(s.Longitude, s.Latitude))];
        int[] departures = [.. Departures()];
        foreach (TravelPlace origin in origins)
        {
            for (int d = 0; d < sites.Count; d++)
            {
                int walk = Minutes(Walking.Seconds(Walking.WalkMetres(origin.Longitude, origin.Latitude, sites[d].Longitude, sites[d].Latitude)));
                if (walk <= MaxStoredMinutes)
                {
                    rows.Add(new TravelTime(origin.Id, sites[d].Id, Walk, walk, null));
                }
            }

            if (network is null)
            {
                continue;
            }

            Dictionary<int, Reached> quickest = Raptor.Quickest(network, network.StopsNear(origin.Longitude, origin.Latitude), egress, departures);
            foreach ((int d, Reached reached) in quickest)
            {
                int minutes = Minutes(reached.Seconds);
                if (minutes <= MaxStoredMinutes)
                {
                    rows.Add(new TravelTime(origin.Id, sites[d].Id, Transit, minutes, reached.Transfers));
                }
            }
        }

        return rows;
    }

    /// <summary>The quickest way from each origin to each site, either mode.</summary>
    public static Dictionary<(Guid Origin, Guid Site), int> Quickest(IEnumerable<TravelTime> times)
    {
        ArgumentNullException.ThrowIfNull(times);
        Dictionary<(Guid, Guid), int> best = [];
        foreach (TravelTime t in times)
        {
            if (!best.TryGetValue((t.OriginId, t.SiteId), out int m) || t.Minutes < m)
            {
                best[(t.OriginId, t.SiteId)] = t.Minutes;
            }
        }

        return best;
    }

    private static int Minutes(int seconds) => (int)Math.Ceiling(seconds / 60.0);
}

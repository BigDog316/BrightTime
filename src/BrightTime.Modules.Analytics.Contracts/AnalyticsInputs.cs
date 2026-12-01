namespace BrightTime.Modules.Analytics.Contracts;

/// <summary>
/// The age bands analytics counts in (D144): the census's school-age bands, as supply against need
/// uses them, so a dashboard's participation sits beside its population; then everyone else.
/// </summary>
public static class AnalyticsAgeBands
{
    public const string FiveToNine = "5_9";

    public const string TenToFourteen = "10_14";

    public const string FifteenToSeventeen = "15_17";

    /// <summary>Under 5 or 18 and over.</summary>
    public const string Other = "other";

    /// <summary>No month of birth recorded.</summary>
    public const string Unknown = "unknown";

    public static readonly string[] All = [FiveToNine, TenToFourteen, FifteenToSeventeen, Other, Unknown];

    /// <summary>The band of someone born in <paramref name="birthMonth"/>, on <paramref name="day"/>.</summary>
    public static string On(DateOnly? birthMonth, DateOnly day)
    {
        if (birthMonth is not { } born)
        {
            return Unknown;
        }

        // Born some time in that month: taken as its first day, as the rest of the platform does.
        int age = day.Year - born.Year - (day < born.AddYears(day.Year - born.Year) ? 1 : 0);
        return age switch
        {
            >= 5 and <= 9 => FiveToNine,
            >= 10 and <= 14 => TenToFourteen,
            >= 15 and <= 17 => FifteenToSeventeen,
            _ => Other,
        };
    }
}

/// <summary>What a dashboard is broken down by.</summary>
public static class AnalyticsDimensions
{
    public const string Neighbourhood = "neighbourhood";

    public const string AgeBand = "age_band";

    public const string Category = "category";

    /// <summary>One organisation's own listings (D145).</summary>
    public const string Listing = "listing";

    /// <summary>The county's dashboard.</summary>
    public static readonly string[] All = [Neighbourhood, AgeBand, Category];

    /// <summary>An organisation's dashboard.</summary>
    public static readonly string[] Provider = [Listing, AgeBand];
}

/// <summary>
/// One young person's attendance at one listing on one day, as the rollup hands it to Analytics
/// (D144), before anything is stored: <see cref="PersonId"/> becomes a keyed pseudonym and nothing
/// else about them goes further than their age band. <see cref="Sessions"/> is how many meetings
/// the listing held that day.
/// </summary>
public sealed record ParticipationInput(
    DateOnly Day, Guid PersonId, Guid ListingId, Guid OrgId, Guid? NeighbourhoodId, Guid? CategoryId, string AgeBand, string Modality,
    int Sessions, int Present, int Absent, int Minutes);

/// <summary>Someone waiting for a seat, with their age band now.</summary>
public sealed record WaitingInput(Guid PersonId, string AgeBand);

/// <summary>A live listing's built-in seats today, and who is waiting for one.</summary>
public sealed record SeatInput(Guid ListingId, Guid OrgId, Guid? NeighbourhoodId, Guid? CategoryId, int Capacity, int Filled, IReadOnlyList<WaitingInput> Waiting);

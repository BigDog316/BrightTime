namespace BrightTime.Modules.Landscape.Contracts;

/// <summary>
/// The school-age bands supply is counted against (D141): the census's own, so a neighbourhood's
/// population in each is read off its tables and never estimated. <see cref="SchoolAge"/> is the
/// other three together.
/// </summary>
public static class SupplyAgeBands
{
    public const string FiveToNine = "5_9";

    public const string TenToFourteen = "10_14";

    public const string FifteenToSeventeen = "15_17";

    public const string SchoolAge = "5_17";

    /// <summary>The three that add up to <see cref="SchoolAge"/>.</summary>
    public static readonly string[] Parts = [FiveToNine, TenToFourteen, FifteenToSeventeen];

    /// <summary>Every band, all of school age first.</summary>
    public static readonly string[] All = [SchoolAge, FiveToNine, TenToFourteen, FifteenToSeventeen];

    /// <summary>The ages a band covers, both inclusive.</summary>
    public static (int Low, int High) Ages(string band) => band switch
    {
        FiveToNine => (5, 9),
        TenToFourteen => (10, 14),
        FifteenToSeventeen => (15, 17),
        SchoolAge => (5, 17),
        _ => throw new ArgumentOutOfRangeException(nameof(band), band, "Not a supply age band."),
    };
}

/// <summary>Where a neighbourhood's population figures come from (<c>ck_census_source</c>).</summary>
public static class CensusSources
{
    public const string Acs5 = "acs5";

    public const string Decennial = "decennial";

    public const string LocalEstimate = "local_estimate";

    /// <summary>The ones a county loads from a file; the schema's others wait for their imports.</summary>
    public static readonly string[] Loadable = [Acs5, Decennial, LocalEstimate];
}

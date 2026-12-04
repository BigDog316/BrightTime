using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Provision;

/// <summary>
/// A county to bring on, as one JSON file (D172): the tenant, its domains and languages, its
/// geography, its school districts and schools, and its first network organisers.
/// </summary>
/// <remarks>
/// The taxonomy and the roles aren't in the file: every tenant starts with the standard ones.
/// Census bands and the transit timetable are loaded later in the console (D141, D142).
/// </remarks>
internal sealed record TenantFile
{
    public string Slug { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string RegionName { get; init; } = string.Empty;

    public string RegionKind { get; init; } = "county";

    public string Timezone { get; init; } = string.Empty;

    public string DefaultLocale { get; init; } = "en";

    /// <summary>The languages offered, in the order the site lists them. The default must be one.</summary>
    public IReadOnlyList<string> Locales { get; init; } = [];

    public string StudentPrivacyPack { get; init; } = "us-ferpa-baseline";

    public short MinCellSize { get; init; } = 10;

    /// <summary>How distances read to families: <c>mi</c> (the default) or <c>km</c> (D185).</summary>
    public string DistanceUnit { get; init; } = SharedKernel.Geo.DistanceUnits.MilesCode;

    /// <summary>Who to write to about privacy; the privacy notice shows it (D168).</summary>
    public string? PrivacyContactEmail { get; init; }

    /// <summary>Where the data is kept, as the notice words it: "the United States".</summary>
    public string? DataLocation { get; init; }

    /// <summary>Host names; the first is primary, the address in every link.</summary>
    public IReadOnlyList<string> Domains { get; init; } = [];

    public IReadOnlyList<TenantArea> Areas { get; init; } = [];

    public IReadOnlyList<TenantDistrict> Districts { get; init; } = [];

    public IReadOnlyList<TenantSchool> Schools { get; init; } = [];

    /// <summary>The first network organisers: at least two, since several things need a second person.</summary>
    public IReadOnlyList<string> Organisers { get; init; } = [];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Reads a file. A property the file format doesn't have is refused, so a typo isn't silently dropped.</summary>
    public static TenantFile Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<TenantFile>(json, Json) ?? throw new ProvisionRefusedException(["The file is empty."]);
        }
        catch (JsonException ex)
        {
            throw new ProvisionRefusedException([$"The file isn't a tenant file: {ex.Message}"]);
        }
    }
}

/// <summary>
/// A place: the county, a municipality, a neighbourhood. A boundary is a GeoJSON Polygon or
/// MultiPolygon in WGS 84; a place without one, whose children have one, is their union.
/// </summary>
internal sealed record TenantArea
{
    public string Code { get; init; } = string.Empty;

    public string Kind { get; init; } = string.Empty;

    public string? Parent { get; init; }

    /// <summary>Its name in each language, by locale code.</summary>
    public IReadOnlyDictionary<string, string> Name { get; init; } = new Dictionary<string, string>();

    public JsonElement? Boundary { get; init; }
}

/// <summary>A school district, whose boundary is the union of the places it covers.</summary>
internal sealed record TenantDistrict
{
    public string Name { get; init; } = string.Empty;

    public string? NcesId { get; init; }

    public IReadOnlyList<string> Areas { get; init; } = [];
}

/// <summary>
/// A school: reference data only, so young people can search near their school. Its
/// neighbourhood is the one whose boundary covers it, unless named.
/// </summary>
internal sealed record TenantSchool
{
    public string Name { get; init; } = string.Empty;

    public string? NcesId { get; init; }

    public string? District { get; init; }

    public short? GradeMin { get; init; }

    public short? GradeMax { get; init; }

    /// <summary>[longitude, latitude], as GeoJSON writes a point.</summary>
    public IReadOnlyList<double> Location { get; init; } = [];

    public string? Area { get; init; }
}

/// <summary>The checks a file must pass before anything is written: every problem at once.</summary>
internal static partial class TenantFileRules
{
    public static readonly string[] AreaKinds = ["county", "municipality", "village", "school_district", "census_tract", "neighbourhood", "ward", "custom"];

    private static readonly string[] RegionKinds = ["city", "county", "region", "state"];

    private static readonly string[] PrivacyPacks = ["us-ferpa-baseline", "ny-ed-law-2d", "ca-sopipa"];

    [GeneratedRegex("^[a-z][a-z0-9-]{1,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$", RegexOptions.CultureInvariant)]
    private static partial Regex HostPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    /// <summary>What's wrong with the file, or nothing.</summary>
    public static IReadOnlyList<string> Problems(TenantFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        List<string> problems = [];

        if (!SlugPattern().IsMatch(file.Slug))
        {
            problems.Add($"slug \"{file.Slug}\": lower-case letters, digits and hyphens, starting with a letter, 2 to 63 long.");
        }

        Text("displayName", file.DisplayName);
        Text("regionName", file.RegionName);
        if (!RegionKinds.Contains(file.RegionKind, StringComparer.Ordinal))
        {
            problems.Add($"regionKind \"{file.RegionKind}\": one of {string.Join(", ", RegionKinds)}.");
        }

        if (!TimeZoneInfo.TryFindSystemTimeZoneById(file.Timezone, out TimeZoneInfo? zone) || !zone.HasIanaId)
        {
            problems.Add($"timezone \"{file.Timezone}\": an IANA time zone, such as America/New_York.");
        }

        CheckLocales();

        if (!PrivacyPacks.Contains(file.StudentPrivacyPack, StringComparer.Ordinal))
        {
            problems.Add($"studentPrivacyPack \"{file.StudentPrivacyPack}\": one of {string.Join(", ", PrivacyPacks)}.");
        }

        if (file.MinCellSize < 5)
        {
            problems.Add("minCellSize: 5 or more; smaller counts are hidden in reports.");
        }

        if (file.DistanceUnit is not (SharedKernel.Geo.DistanceUnits.MilesCode or SharedKernel.Geo.DistanceUnits.KilometresCode))
        {
            problems.Add($"distanceUnit \"{file.DistanceUnit}\": mi or km.");
        }

        // Both are required: the privacy notice and the parents' bill of rights show them (D168),
        // and nothing in the consoles sets them later.
        if (file.PrivacyContactEmail is not { } privacy || !IsEmail(privacy))
        {
            problems.Add($"privacyContactEmail \"{file.PrivacyContactEmail}\": an email address, which the privacy notice shows.");
        }

        if (file.DataLocation is not { } where || where.Trim().Length is < 2 or > 200)
        {
            problems.Add("dataLocation: 2 to 200 characters, such as \"the United States\".");
        }

        CheckDomains();
        HashSet<string> areas = CheckAreas();
        HashSet<string> districts = CheckDistricts(areas);
        CheckSchools(areas, districts);
        CheckOrganisers();
        return problems;

        void Text(string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 200)
            {
                problems.Add($"{name}: 1 to 200 characters.");
            }
        }

        void CheckLocales()
        {
            if (file.Locales.Count == 0)
            {
                problems.Add("locales: at least one, such as [\"en\", \"es\"].");
            }

            foreach (string code in file.Locales.Where(c => !Locale.TryFromCode(c, out _)))
            {
                problems.Add($"locales: \"{code}\" isn't offered. These are: {string.Join(", ", Locale.Supported.Select(l => l.Code))}.");
            }

            foreach (string twice in file.Locales.GroupBy(c => c, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key))
            {
                problems.Add($"locales: \"{twice}\" is listed twice.");
            }

            if (!file.Locales.Contains(file.DefaultLocale, StringComparer.Ordinal))
            {
                problems.Add($"defaultLocale \"{file.DefaultLocale}\": must be one of the locales.");
            }
        }

        void CheckDomains()
        {
            if (file.Domains.Count == 0)
            {
                problems.Add("domains: at least one; the first is the address in every link.");
            }

            foreach (string host in file.Domains.Where(h => h.Length > 253 || !HostPattern().IsMatch(h)))
            {
                problems.Add($"domains: \"{host}\" isn't a lower-case host name.");
            }

            foreach (string twice in file.Domains.GroupBy(h => h, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key))
            {
                problems.Add($"domains: \"{twice}\" is listed twice.");
            }
        }

        HashSet<string> CheckAreas()
        {
            HashSet<string> codes = new(StringComparer.OrdinalIgnoreCase);
            foreach (TenantArea area in file.Areas)
            {
                string at = $"areas[\"{area.Code}\"]";
                if (!CodePattern().IsMatch(area.Code))
                {
                    problems.Add($"{at}: code is lower-case letters, digits and hyphens, up to 63.");
                }
                else if (!codes.Add(area.Code))
                {
                    problems.Add($"{at}: the code is used twice.");
                }

                if (!AreaKinds.Contains(area.Kind, StringComparer.Ordinal))
                {
                    problems.Add($"{at}: kind \"{area.Kind}\" is one of {string.Join(", ", AreaKinds)}.");
                }

                if (!area.Name.TryGetValue(file.DefaultLocale, out string? name) || string.IsNullOrWhiteSpace(name))
                {
                    problems.Add($"{at}: needs a name in the default language, \"{file.DefaultLocale}\".");
                }

                foreach (string locale in area.Name.Keys.Where(k => !file.Locales.Contains(k, StringComparer.Ordinal)))
                {
                    problems.Add($"{at}: a name in \"{locale}\", which isn't one of the locales.");
                }

                if (area.Boundary is { } boundary
                    && (boundary.ValueKind != JsonValueKind.Object
                        || !boundary.TryGetProperty("type", out JsonElement type)
                        || type.GetString() is not ("Polygon" or "MultiPolygon")))
                {
                    problems.Add($"{at}: boundary is a GeoJSON Polygon or MultiPolygon.");
                }
            }

            Dictionary<string, TenantArea> byCode = file.Areas.Where(a => CodePattern().IsMatch(a.Code))
                .GroupBy(a => a.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (TenantArea area in file.Areas.Where(a => a.Parent is not null))
            {
                if (!byCode.ContainsKey(area.Parent!))
                {
                    problems.Add($"areas[\"{area.Code}\"]: parent \"{area.Parent}\" isn't one of the areas.");
                    continue;
                }

                // Walk up; a chain longer than the list is a loop.
                string? up = area.Parent;
                for (int steps = 0; up is not null; steps++)
                {
                    if (steps > file.Areas.Count || string.Equals(up, area.Code, StringComparison.OrdinalIgnoreCase))
                    {
                        problems.Add($"areas[\"{area.Code}\"]: its parents go round in a loop.");
                        break;
                    }

                    up = byCode.TryGetValue(up, out TenantArea? next) ? next.Parent : null;
                }
            }

            if (!file.Areas.Any(a => a.Kind == "neighbourhood" && a.Boundary is not null))
            {
                problems.Add("areas: at least one neighbourhood with a boundary; the finder searches by neighbourhood.");
            }

            return codes;
        }

        HashSet<string> CheckDistricts(HashSet<string> areaCodes)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (TenantDistrict district in file.Districts)
            {
                string at = $"districts[\"{district.Name}\"]";
                if (string.IsNullOrWhiteSpace(district.Name) || district.Name.Length > 200)
                {
                    problems.Add("districts: every district has a name of up to 200 characters.");
                }
                else if (!names.Add(district.Name))
                {
                    problems.Add($"{at}: the name is used twice.");
                }

                if (district.Areas.Count == 0)
                {
                    problems.Add($"{at}: lists the areas it covers, for its boundary.");
                }

                foreach (string code in district.Areas.Where(c => !areaCodes.Contains(c)))
                {
                    problems.Add($"{at}: area \"{code}\" isn't one of the areas.");
                }
            }

            return names;
        }

        void CheckSchools(HashSet<string> areaCodes, HashSet<string> districtNames)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (TenantSchool school in file.Schools)
            {
                string at = $"schools[\"{school.Name}\"]";
                if (string.IsNullOrWhiteSpace(school.Name) || school.Name.Length > 200)
                {
                    problems.Add("schools: every school has a name of up to 200 characters.");
                }
                else if (!names.Add(school.Name))
                {
                    problems.Add($"{at}: the name is used twice.");
                }

                if (school.District is { } district && !districtNames.Contains(district))
                {
                    problems.Add($"{at}: district \"{district}\" isn't one of the districts.");
                }

                if (school.Area is { } area && !areaCodes.Contains(area))
                {
                    problems.Add($"{at}: area \"{area}\" isn't one of the areas.");
                }

                // -1 is pre-kindergarten, 0 kindergarten.
                if (school.GradeMin is < -1 or > 12 || school.GradeMax is < -1 or > 12 || school.GradeMin > school.GradeMax)
                {
                    problems.Add($"{at}: grades run from -1 (pre-K) to 12, the lowest first.");
                }

                if (school.Location.Count != 2 || school.Location[0] is < -180 or > 180 || school.Location[1] is < -90 or > 90)
                {
                    problems.Add($"{at}: location is [longitude, latitude].");
                }
            }
        }

        void CheckOrganisers()
        {
            HashSet<string> distinct = new(file.Organisers.Where(IsEmail).Select(o => o.Trim()), StringComparer.OrdinalIgnoreCase);
            if (distinct.Count < 2)
            {
                problems.Add("organisers: at least two different people. A second is needed to switch a district on, approve a breach notice, and more.");
            }

            foreach (string email in file.Organisers.Where(e => !IsEmail(e)))
            {
                problems.Add($"organisers: \"{email}\" isn't an email address.");
            }
        }
    }

    public static bool IsEmail(string value) => value.Length <= 320 && EmailPattern().IsMatch(value.Trim());
}

/// <summary>Nothing was written, and why: every problem found.</summary>
internal sealed class ProvisionRefusedException : Exception
{
    public ProvisionRefusedException(IReadOnlyList<string> problems)
        : base(string.Join(Environment.NewLine, problems)) => Problems = problems;

    public ProvisionRefusedException() => Problems = [];

    public ProvisionRefusedException(string message) : base(message) => Problems = [message];

    public ProvisionRefusedException(string message, Exception innerException) : base(message, innerException) => Problems = [message];

    public IReadOnlyList<string> Problems { get; }
}

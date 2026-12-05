using System.Globalization;
using System.Text;

namespace BrightTime.Ui.Shared.Api;

/// <summary>
/// A search, as the filter sheet sets it: the subset of <c>GET /public/listings</c>'s
/// parameters the app offers (docs/plan/05). Empty values are left out of the query.
/// </summary>
public sealed record SearchFilters
{
    public const string Relevance = "relevance";
    public const string Soonest = "soonest";
    public const string Newest = "newest";

    /// <summary>Nearest the school or the address first; with neither, the server's usual order.</summary>
    public const string Nearest = "nearest";

    /// <summary>The longest address the API takes.</summary>
    public const int MaxAddressLength = 200;

    /// <summary>The fewest characters the server suggests addresses from (D192).</summary>
    public const int MinSuggestLength = 6;

    public string? Text { get; init; }

    /// <summary>Listing kinds as the API names them: <c>program</c>, <c>event</c>, <c>job</c>, <c>resource</c>.</summary>
    public IReadOnlyList<string> Kinds { get; init; } = [];

    /// <summary>Category codes; a listing in any of them matches.</summary>
    public IReadOnlyList<string> Categories { get; init; } = [];

    public int? Age { get; init; }

    public bool FreeOnly { get; init; }

    /// <summary>Highest price, in whole dollars.</summary>
    public int? MaxCostDollars { get; init; }

    public bool MealsProvided { get; init; }

    public bool TransportProvided { get; init; }

    public bool DropIn { get; init; }

    /// <summary>A neighbourhood code: listings in or near it. The device's position never leaves it.</summary>
    public string? NearNeighbourhood { get; init; }

    /// <summary>A school's id, from <c>/public/schools</c> (D184).</summary>
    public Guid? NearSchool { get; init; }

    /// <summary>A typed address: the server geocodes it for the one request and keeps nothing (D183).</summary>
    public string? NearAddress { get; init; }

    /// <summary>Which of the address's places was meant, by its label, when the server found it in more than one (D187).</summary>
    public string? AddressChoice { get; init; }

    /// <summary>How far from the school or the address, in metres; sent only with one of them.</summary>
    public int? RadiusMetres { get; init; }

    public string Sort { get; init; } = Relevance;

    public static SearchFilters StartingSoon { get; } = new() { Sort = Soonest };

    /// <summary>How many filters are set, for the filter button's badge. The text and sort are not filters.</summary>
    public int Count =>
        Kinds.Count + Categories.Count + (Age is null ? 0 : 1) + (FreeOnly ? 1 : 0) + (MaxCostDollars is null ? 0 : 1)
        + (MealsProvided ? 1 : 0) + (TransportProvided ? 1 : 0) + (DropIn ? 1 : 0) + (NearNeighbourhood is null ? 0 : 1)
        + (NearSchool is null ? 0 : 1) + (string.IsNullOrWhiteSpace(NearAddress) ? 0 : 1);

    /// <summary>Whether the server refused the search's address: not found in the county closely enough, or found in more than one place.</summary>
    public static bool IsAddressRefused(ApiProblem? problem) =>
        problem is { Status: 400, Errors: { } errors } && errors.ContainsKey("nearAddress");

    /// <summary>The places the server found the address in, to choose from (D187); none when it wasn't that.</summary>
    public static IReadOnlyList<string> AddressChoices(ApiProblem? problem) =>
        problem is not null && IsAddressRefused(problem) ? problem.Argument("nearAddressChoices") : [];

    /// <summary>The query string, without the leading <c>?</c>.</summary>
    public string ToQuery(string? cursor = null, int? limit = null)
    {
        StringBuilder query = new();
        Add("q", string.IsNullOrWhiteSpace(Text) ? null : Text.Trim());
        foreach (string kind in Kinds)
        {
            Add("kind", kind);
        }

        foreach (string category in Categories)
        {
            Add("category", category);
        }

        Add("age", Age?.ToString(CultureInfo.InvariantCulture));
        Add("free", FreeOnly ? "true" : null);
        Add("maxCost", MaxCostDollars?.ToString(CultureInfo.InvariantCulture));
        Add("mealsProvided", MealsProvided ? "true" : null);
        Add("transportProvided", TransportProvided ? "true" : null);
        Add("dropIn", DropIn ? "true" : null);
        Add("nearNeighbourhood", NearNeighbourhood);
        Add("nearSchool", NearSchool?.ToString());
        string? address = string.IsNullOrWhiteSpace(NearAddress) ? null : NearAddress.Trim();
        Add("nearAddress", address);
        Add("addressChoice", address is null || string.IsNullOrWhiteSpace(AddressChoice) ? null : AddressChoice.Trim());
        Add("radiusM", NearSchool is null && address is null ? null : RadiusMetres?.ToString(CultureInfo.InvariantCulture));
        Add("sort", Sort == Relevance ? null : Sort);
        Add("cursor", cursor);
        Add("limit", limit?.ToString(CultureInfo.InvariantCulture));
        return query.ToString();

        void Add(string name, string? value)
        {
            if (value is null)
            {
                return;
            }

            if (query.Length > 0)
            {
                query.Append('&');
            }

            query.Append(name).Append('=').Append(Uri.EscapeDataString(value));
        }
    }
}

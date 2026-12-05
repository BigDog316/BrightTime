namespace BrightTime.Ui.Shared.Api;

/// <summary>
/// The filter sheet's one place to search near (D184): a neighbourhood, a school or an address.
/// Choosing one clears the others, as the API takes only one.
/// </summary>
public sealed class PlaceChoice
{
    /// <summary>A neighbourhood's code, or empty.</summary>
    public string Neighbourhood { get; private set; } = "";

    /// <summary>A school's id as the select holds it, or empty.</summary>
    public string School { get; private set; } = "";

    /// <summary>A typed address, or empty.</summary>
    public string Address { get; private set; } = "";

    /// <summary>Which of the address's places was meant (D187), or empty; typing another address forgets it.</summary>
    public string AddressChoice { get; private set; } = "";

    /// <summary>The radius as the select holds it, in metres, or empty for any distance.</summary>
    public string Radius { get; set; } = "";

    /// <summary>A radius means something only from a school or an address.</summary>
    public bool TakesRadius => School.Length > 0 || Address.Trim().Length > 0;

    public void ChooseNeighbourhood(string? code)
    {
        Neighbourhood = code?.Trim() ?? "";
        if (Neighbourhood.Length > 0)
        {
            (School, Address) = ("", "");
        }
    }

    public void ChooseSchool(string? id)
    {
        School = id?.Trim() ?? "";
        if (School.Length > 0)
        {
            (Neighbourhood, Address) = ("", "");
        }
    }

    public void ChooseAddress(string? address)
    {
        if (!string.Equals(Address.Trim(), address?.Trim(), StringComparison.Ordinal))
        {
            AddressChoice = "";
        }

        Address = address ?? "";
        if (Address.Trim().Length > 0)
        {
            (Neighbourhood, School) = ("", "");
        }
    }

    /// <summary>One of the places the server found the address in (D187).</summary>
    public void ChooseAddressPlace(string? place) => AddressChoice = place?.Trim() ?? "";

    public void Clear() => (Neighbourhood, School, Address, AddressChoice, Radius) = ("", "", "", "", "");

    /// <summary>These choices, onto a search.</summary>
    public SearchFilters ApplyTo(SearchFilters filters)
    {
        ArgumentNullException.ThrowIfNull(filters);
        string address = Address.Trim();
        return filters with
        {
            NearNeighbourhood = Neighbourhood.Length == 0 ? null : Neighbourhood,
            NearSchool = Guid.TryParse(School, out Guid school) ? school : null,
            NearAddress = address.Length == 0 ? null : address,
            AddressChoice = address.Length == 0 || AddressChoice.Length == 0 ? null : AddressChoice,
            RadiusMetres = TakesRadius && int.TryParse(Radius, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int metres)
                ? metres
                : null,
        };
    }
}

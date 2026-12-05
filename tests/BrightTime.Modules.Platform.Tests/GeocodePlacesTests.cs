using BrightTime.Abstractions.Geocoding;
using BrightTime.SharedKernel.Geo;

namespace BrightTime.Modules.Platform.Tests;

/// <summary>The different places a geocoder's matches name (D187), which a person or a site's neighbourhood chooses between.</summary>
public sealed class GeocodePlacesTests
{
    private static GeocodeResult Match(double lat, double lon, string? label, string? full = null, GeocodeAccuracy accuracy = GeocodeAccuracy.Parcel) =>
        new(new Coordinate(lat, lon), accuracy, full, label);

    [Fact]
    public void A_kilometre_on_the_ground_is_measured_as_one()
    {
        // A hundredth of a degree of latitude is about 1,112 metres anywhere.
        new Coordinate(41.20, -73.70).MetresTo(new Coordinate(41.21, -73.70)).ShouldBe(1112, tolerance: 2);
        new Coordinate(41.20, -73.70).MetresTo(new Coordinate(41.20, -73.70)).ShouldBe(0);
    }

    [Fact]
    public void Matches_within_a_kilometre_of_a_better_one_are_the_same_place_and_a_town_is_no_place()
    {
        IReadOnlyList<GeocodeResult> places = GeocodePlaces.Distinct(
        [
            Match(41.200, -73.700, "12 Main Street, Millbrook"),
            Match(41.205, -73.700, "Main Street, Millbrook", accuracy: GeocodeAccuracy.Street),
            Match(41.250, -73.700, "Millbrook", accuracy: GeocodeAccuracy.Locality),
            Match(41.300, -73.700, "Main Street, Eastfield", accuracy: GeocodeAccuracy.Street),
        ]);

        places.Select(p => p.Label).ShouldBe(["12 Main Street, Millbrook", "Main Street, Eastfield"]);
    }

    [Fact]
    public void Places_that_would_read_alike_take_the_geocoders_whole_line_and_every_place_has_a_label()
    {
        IReadOnlyList<GeocodeResult> places = GeocodePlaces.Distinct(
        [
            Match(41.20, -73.70, "Main Street, Millbrook", "Main Street, Millbrook, Washington, New York, 12545"),
            Match(41.30, -73.70, "main street, millbrook", "Main Street, Millbrook, Stanford, New York, 12581"),
            Match(41.40, -73.70, null, "Mill Pond Road, Kettle, New York"),
            Match(41.50, -73.70, null),
            Match(41.60, -73.70, new string('x', 300)),
        ]);

        places.Select(p => p.Label).Take(4).ShouldBe(
        [
            "Main Street, Millbrook, Washington, New York, 12545",
            "Main Street, Millbrook, Stanford, New York, 12581",
            "Mill Pond Road, Kettle, New York",
            "41.5,-73.7",
        ]);
        places[4].Label!.Length.ShouldBe(GeocodePlaces.MaxLabelLength);
    }
}

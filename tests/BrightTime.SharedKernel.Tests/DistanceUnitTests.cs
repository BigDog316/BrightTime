using BrightTime.SharedKernel.Geo;

namespace BrightTime.SharedKernel.Tests;

/// <summary>Miles or kilometres (D185): only what's shown changes, never the metres.</summary>
public sealed class DistanceUnitTests
{
    [Theory]
    [InlineData("mi", DistanceUnit.Miles)]
    [InlineData(" KM ", DistanceUnit.Kilometres)]
    public void A_unit_is_read_from_its_code_and_written_back_as_it(string code, DistanceUnit unit)
    {
        ArgumentNullException.ThrowIfNull(code);
        DistanceUnits.TryParse(code, out DistanceUnit parsed).ShouldBeTrue();
        parsed.ShouldBe(unit);
        parsed.Code().ShouldBe(code.Trim().ToLowerInvariant());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("miles")]
    public void Anything_else_is_not_a_unit_and_reads_as_miles(string? code)
    {
        DistanceUnits.TryParse(code, out DistanceUnit parsed).ShouldBeFalse();
        parsed.ShouldBe(DistanceUnit.Miles);
    }

    [Fact]
    public void The_radii_are_half_a_mile_to_25_in_miles_and_1_to_25_km_in_kilometres_all_inside_the_search_bounds()
    {
        DistanceUnit.Miles.RadiusChoices().ShouldBe([805, 1609, 3219, 8047, 16093, 40234]);
        DistanceUnit.Kilometres.RadiusChoices().ShouldBe([1000, 2000, 5000, 10000, 25000]);
        foreach (int metres in DistanceUnit.Miles.RadiusChoices().Concat(DistanceUnit.Kilometres.RadiusChoices()))
        {
            metres.ShouldBeInRange(Distance.MinSearchRadiusMetres, Distance.MaxSearchRadiusMetres);
        }
    }

    [Theory]
    [InlineData(DistanceUnit.Miles, 805, "0.5")]
    [InlineData(DistanceUnit.Miles, 3219, "2")]
    [InlineData(DistanceUnit.Miles, 40234, "25")]
    [InlineData(DistanceUnit.Miles, 1200, "0.7")]
    [InlineData(DistanceUnit.Kilometres, 2000, "2")]
    [InlineData(DistanceUnit.Kilometres, 2450, "2.5")]
    public void An_amount_has_one_decimal_place_and_none_on_a_whole_number(DistanceUnit unit, double metres, string shown) =>
        unit.AmountText(metres).ShouldBe(shown);
}

namespace BrightTime.SharedKernel.Geo;

/// <summary>A box in degrees (WGS 84), west to east and south to north: a county's extent, say.</summary>
public readonly record struct GeoBox(double West, double South, double East, double North)
{
    public bool Contains(Coordinate point) =>
        point.Longitude >= West && point.Longitude <= East && point.Latitude >= South && point.Latitude <= North;
}

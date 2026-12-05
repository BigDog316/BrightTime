using System.Globalization;

namespace BrightTime.SharedKernel.Geo;

/// <summary>
/// A WGS 84 point. Validated on construction, because an unvalidated
/// latitude/longitude pair silently becomes a point in the Gulf of Guinea and
/// every distance search quietly returns nothing.
/// </summary>
public readonly record struct Coordinate
{
    public const int Srid = 4326;

    public Coordinate(double latitude, double longitude)
    {
        if (double.IsNaN(latitude) || latitude is < -90 or > 90)
        {
            throw new ArgumentOutOfRangeException(nameof(latitude), latitude, "Latitude must be between -90 and 90.");
        }

        if (double.IsNaN(longitude) || longitude is < -180 or > 180)
        {
            throw new ArgumentOutOfRangeException(nameof(longitude), longitude, "Longitude must be between -180 and 180.");
        }

        Latitude = latitude;
        Longitude = longitude;
    }

    public double Latitude { get; }

    public double Longitude { get; }

    public static bool TryCreate(double latitude, double longitude, out Coordinate coordinate)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) ||
            latitude is < -90 or > 90 || longitude is < -180 or > 180)
        {
            coordinate = default;
            return false;
        }

        coordinate = new Coordinate(latitude, longitude);
        return true;
    }

    /// <summary>The great-circle distance to <paramref name="other"/>, in metres, on a sphere of the Earth's mean radius.</summary>
    public double MetresTo(Coordinate other)
    {
        const double EarthMetres = 6_371_008.8;
        double lat1 = double.DegreesToRadians(Latitude);
        double lat2 = double.DegreesToRadians(other.Latitude);
        double dLat = lat2 - lat1;
        double dLon = double.DegreesToRadians(other.Longitude - Longitude);
        double h = (Math.Sin(dLat / 2) * Math.Sin(dLat / 2)) + (Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2));
        return 2 * EarthMetres * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Latitude:0.######},{Longitude:0.######}");
}

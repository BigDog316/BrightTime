using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Platform.Domain;
using BrightTime.SharedKernel.Geo;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Platform.Persistence;

/// <summary>Taxonomy and geography lookups for other modules, read inside a tenant transaction.</summary>
public sealed class PlatformQueries(PlatformDbContext db) : ITaxonomyQueries, IGeographyQueries, IFeatureFlags
{
    public Task<bool> IsEnabledAsync(string key, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(ct => db.FeatureFlags.AsNoTracking().AnyAsync(f => f.Key == key && f.IsEnabled, ct), cancellationToken);

    public Task<IReadOnlySet<string>> EnabledAsync(string prefix, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlySet<string>>(async ct => (await db.FeatureFlags.AsNoTracking()
            .Where(f => f.IsEnabled && f.Key.StartsWith(prefix))
            .Select(f => f.Key)
            .ToListAsync(ct).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal), cancellationToken);

    private const string FallbackLocale = "en";

    public Task<IReadOnlyList<TermSummary>> GetTermsAsync(
        IReadOnlyCollection<Guid> termIds,
        string locale,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(termIds);

        if (termIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<TermSummary>>([]);
        }

        Guid[] ids = [.. termIds.Distinct()];

        return db.InTransactionAsync<IReadOnlyList<TermSummary>>(async ct =>
        {
            List<TaxonomyTerm> terms = await db.TaxonomyTerms
                .AsNoTracking()
                .Where(t => ids.Contains(t.Id))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            List<TaxonomyTermName> names = await db.TaxonomyTermNames
                .AsNoTracking()
                .Where(n => ids.Contains(n.TermId) && (n.Locale == locale || n.Locale == FallbackLocale))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return [.. terms.Select(t => new TermSummary(
                t.Id,
                t.Vocabulary,
                t.Code,
                Pick(names.Where(n => n.TermId == t.Id).Select(n => (n.Locale, n.Name)), locale)))];
        }, cancellationToken);
    }

    public Task<IReadOnlyList<VocabularyTerm>> GetVocabularyAsync(
        string vocabulary,
        string locale,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vocabulary);

        return db.InTransactionAsync<IReadOnlyList<VocabularyTerm>>(async ct =>
        {
            List<TaxonomyTerm> terms = await db.TaxonomyTerms
                .AsNoTracking()
                .Where(t => t.Vocabulary == vocabulary && t.IsActive)
                .OrderBy(t => t.SortOrder).ThenBy(t => t.Code)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            Guid[] ids = [.. terms.Select(t => t.Id)];
            List<TaxonomyTermName> names = await db.TaxonomyTermNames
                .AsNoTracking()
                .Where(n => ids.Contains(n.TermId) && (n.Locale == locale || n.Locale == FallbackLocale))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return [.. terms.Select(t => new VocabularyTerm(
                t.Id,
                t.Code,
                Pick(names.Where(n => n.TermId == t.Id).Select(n => (n.Locale, n.Name)), locale) ?? t.Code,
                t.ParentId,
                t.SortOrder))];
        }, cancellationToken);
    }

    public Task<IReadOnlyDictionary<Guid, string>> GetNeighbourhoodNamesAsync(
        IReadOnlyCollection<Guid> neighbourhoodIds,
        string locale,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(neighbourhoodIds);

        if (neighbourhoodIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
        }

        Guid[] ids = [.. neighbourhoodIds.Distinct()];

        return db.InTransactionAsync<IReadOnlyDictionary<Guid, string>>(async ct =>
        {
            List<NeighbourhoodName> names = await db.NeighbourhoodNames
                .AsNoTracking()
                .Where(n => ids.Contains(n.NeighbourhoodId) && (n.Locale == locale || n.Locale == FallbackLocale))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            Dictionary<Guid, string> result = [];
            foreach (IGrouping<Guid, NeighbourhoodName> group in names.GroupBy(n => n.NeighbourhoodId))
            {
                string? name = Pick(group.Select(n => (n.Locale, n.Name)), locale);
                if (name is not null)
                {
                    result[group.Key] = name;
                }
            }

            return result;
        }, cancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "A constant statement; the locale is a bound parameter.")]
    public Task<Guid?> GetNeighbourhoodAtAsync(double longitude, double latitude, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<Guid?>(async ct =>
        {
            // Under the tenant policy, as every read here. The smallest that covers it, should two overlap.
            List<Guid> found = await db.Database.SqlQuery<Guid>(
                    $"""
                     select n.id as "Value"
                       from platform.neighbourhood n
                      where n.kind = 'neighbourhood' and n.boundary is not null
                        and (n.effective_to is null or n.effective_to >= current_date)
                        and st_covers(n.boundary, st_setsrid(st_makepoint({longitude}, {latitude}), 4326)::geography)
                      order by st_area(n.boundary), n.id
                      limit 1
                     """)
                .ToListAsync(ct).ConfigureAwait(false);
            return found.Count == 0 ? null : found[0];
        }, cancellationToken);

    public Task<GeoBox?> GetExtentAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<GeoBox?>(async ct =>
        {
            // Every current area of any kind, the county's own outline among them when it has one.
            List<Extent> found = await db.Database.SqlQuery<Extent>(
                    $"""
                     select st_xmin(e) as "West", st_ymin(e) as "South", st_xmax(e) as "East", st_ymax(e) as "North"
                       from (select st_extent(n.boundary::geometry)::geometry as e
                               from platform.neighbourhood n
                              where n.boundary is not null and (n.effective_to is null or n.effective_to >= current_date)) x
                      where e is not null
                     """)
                .ToListAsync(ct).ConfigureAwait(false);
            return found is [{ } box] ? new GeoBox(box.West, box.South, box.East, box.North) : null;
        }, cancellationToken);

    internal sealed record Extent(double West, double South, double East, double North);

    public Task<IReadOnlyList<SchoolPlace>> GetSchoolPlacesAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<SchoolPlace>>(async ct =>
            [.. (await db.Database.SqlQuery<SchoolPoint>(
                    $"""
                     select id as "Id", name as "Name", st_y(location::geometry) as "Latitude", st_x(location::geometry) as "Longitude"
                       from platform.school where is_active and location is not null order by name, id
                     """)
                .ToListAsync(ct).ConfigureAwait(false))
                .Select(s => new SchoolPlace(s.Id, s.Name, new Coordinate(s.Latitude, s.Longitude)))], cancellationToken);

    internal sealed record SchoolPoint(Guid Id, string Name, double Latitude, double Longitude);

    public Task<IReadOnlyList<SchoolDistrictEntry>> GetSchoolDistrictsAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<SchoolDistrictEntry>>(async ct =>
            await db.Database.SqlQuery<SchoolDistrictEntry>(
                    $"select id as \"Id\", name as \"Name\" from platform.school_district order by name, id")
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    public Task<IReadOnlyList<SchoolEntry>> GetSchoolsAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<SchoolEntry>>(async ct =>
            await db.Database.SqlQuery<SchoolEntry>(
                    $"""
                     select id as "Id", district_id as "DistrictId", name as "Name", nces_school_id as "NcesSchoolId"
                       from platform.school where is_active order by name, id
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    public Task<IReadOnlyList<NeighbourhoodEntry>> GetNeighbourhoodListAsync(string locale, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<NeighbourhoodEntry>>(async ct =>
            await db.Database.SqlQuery<NeighbourhoodEntry>(
                    $"""
                     select n.id as "Id", n.code::text as "Code",
                            coalesce((select nm.name from platform.neighbourhood_name nm where nm.neighbourhood_id = n.id and nm.locale = {locale}),
                                     (select nm.name from platform.neighbourhood_name nm where nm.neighbourhood_id = n.id and nm.locale = 'en'),
                                     n.code::text) as "Name",
                            (select p.code::text from platform.neighbourhood p where p.id = n.parent_id) as "ParentCode"
                       from platform.neighbourhood n
                      where n.kind = 'neighbourhood' and (n.effective_to is null or n.effective_to >= current_date)
                      order by 3, 2
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    public Task<IReadOnlyList<NeighbourhoodShape>> GetNeighbourhoodsAsync(string locale, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<NeighbourhoodShape>>(async ct =>
        {
            // Raw SQL for the spatial functions; inside the context's transaction, so under the
            // tenant policy like everything else. Simplified to about 10 m and five decimals:
            // a map outline, a fraction of the full geometry's size.
            System.Data.Common.DbConnection connection = db.Database.GetDbConnection();
            await using System.Data.Common.DbCommand command = connection.CreateCommand();
            command.Transaction = Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(db.Database.CurrentTransaction!);
            command.CommandText =
                """
                select n.id, n.code::text,
                       coalesce((select nm.name from platform.neighbourhood_name nm where nm.neighbourhood_id = n.id and nm.locale = @locale),
                                (select nm.name from platform.neighbourhood_name nm where nm.neighbourhood_id = n.id and nm.locale = 'en'),
                                n.code::text),
                       st_asgeojson(st_simplifypreservetopology(n.boundary::geometry, 0.0001), 5),
                       st_x(n.centroid::geometry), st_y(n.centroid::geometry)
                  from platform.neighbourhood n
                 where n.kind = 'neighbourhood' and n.boundary is not null and n.centroid is not null
                   and (n.effective_to is null or n.effective_to >= current_date)
                 order by 3
                """;
            System.Data.Common.DbParameter p = command.CreateParameter();
            p.ParameterName = "locale";
            p.Value = locale;
            command.Parameters.Add(p);

            List<NeighbourhoodShape> shapes = [];
            await using System.Data.Common.DbDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                shapes.Add(new NeighbourhoodShape(
                    reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                    Rings(reader.GetString(3)), reader.GetDouble(4), reader.GetDouble(5)));
            }

            return shapes;
        }, cancellationToken);

    /// <summary>The rings of a GeoJSON Polygon or MultiPolygon, in order.</summary>
    internal static IReadOnlyList<IReadOnlyList<(double, double)>> Rings(string geoJson)
    {
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(geoJson);
        System.Text.Json.JsonElement root = doc.RootElement;
        System.Text.Json.JsonElement coordinates = root.GetProperty("coordinates");
        IEnumerable<System.Text.Json.JsonElement> polygons = root.GetProperty("type").GetString() == "MultiPolygon"
            ? coordinates.EnumerateArray()
            : [coordinates];

        List<IReadOnlyList<(double, double)>> rings = [];
        foreach (System.Text.Json.JsonElement polygon in polygons)
        {
            foreach (System.Text.Json.JsonElement ring in polygon.EnumerateArray())
            {
                rings.Add([.. ring.EnumerateArray().Select(pt => (pt[0].GetDouble(), pt[1].GetDouble()))]);
            }
        }

        return rings;
    }

    /// <summary>The requested locale if present, otherwise English, otherwise nothing.</summary>
    private static string? Pick(IEnumerable<(string Locale, string Name)> names, string locale)
    {
        List<(string Locale, string Name)> list = [.. names];
        return list.FirstOrDefault(n => n.Locale == locale).Name
               ?? list.FirstOrDefault(n => n.Locale == FallbackLocale).Name;
    }
}

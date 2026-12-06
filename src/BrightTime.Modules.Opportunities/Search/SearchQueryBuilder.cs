using System.Globalization;
using System.Text;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.SharedKernel.Geo;
using BrightTime.SharedKernel.Paging;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Modules.Opportunities.Search;

/// <summary>A composed statement and the values it binds. Values never appear in <see cref="Sql"/>.</summary>
public sealed record BuiltQuery(string Sql, IReadOnlyDictionary<string, object?> Parameters);

/// <summary>
/// Composes the finder's SQL from only the filters a caller supplied.
/// </summary>
/// <remarks>
/// <para>
/// The statement contains no caller-supplied text. Every value is bound as a
/// named parameter, and the SQL is assembled from fixed fragments chosen by
/// which filters are present. A query with no origin has no distance
/// predicate at all, rather than a <c>(:origin is null or …)</c> guard, which
/// keeps the planner from costing a dead branch and keeps each filter shape
/// with its own cached plan.
/// </para>
/// <para>
/// A text search is always full text. When <see cref="BuildWordProbe"/> finds that its words as
/// written match nothing (D113), <see cref="BuildCorrection"/> replaces each word the catalogue
/// doesn't have with its nearest one, and the corrected words are searched instead (D197). So a
/// misspelt search costs a millisecond's correction more than a correctly spelt one.
/// </para>
/// <para>
/// Keyset pagination only. The comparison and the id direction always agree
/// with the sort direction, so tied scores or equal start times cannot skip or
/// repeat rows across a page boundary.
/// </para>
/// </remarks>
public static class SearchQueryBuilder
{
    /// <summary>
    /// The origin as a geography point, built from two bound numbers. Inline
    /// rather than a bound geometry, so the caller never has to serialise a
    /// spatial type, and the distance and radius predicates share one definition.
    /// </summary>
    internal const string OriginExpression =
        "st_setsrid(st_makepoint(@origin_lon, @origin_lat), 4326)::geography";

    /// <summary>
    /// The <c>strict_word_similarity</c> a word of the catalogue must reach with a misspelt word
    /// for <c>&lt;&lt;%</c> to offer it as the correction (D197). pg_trgm's default, chosen on
    /// measurement rather than inherited: it finds single-letter typos ("robtics", "baskitball")
    /// that plain word similarity at its 0.6 default misses, and it does not match a fragment of
    /// a longer word ("ball" in "basketball", "car" in "careers"). See docs/plan/03, "Typo tolerance".
    /// </summary>
    public const double FuzzyThreshold = 0.5;

    public static BuiltQuery Build(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tenant_id"] = query.TenantId,
            ["page_size"] = query.PageSize.FetchCount,

            // Bound rather than now(): every page of one search scores at the same instant.
            ["as_of"] = (query.After?.AsOf ?? query.AsOf
                ?? throw new ArgumentException("A finder query must say when it is measured: set AsOf, or page from a cursor that carries it.", nameof(query)))
                .ToUniversalTime(),
        };

        var predicates = new StringBuilder();
        AddFilterPredicates(query, predicates, parameters);

        bool hasText = !string.IsNullOrWhiteSpace(query.Text);
        bool hasOrigin = query.Origin is not null;
        string sort = SortClause(query.Sort, hasOrigin);

        var sql = new StringBuilder();
        sql.Append("with matched as (\n");
        sql.Append("  select ls.listing_id, ls.site_id, ls.slug, ls.title, ls.summary, ls.org_id, ls.kind,\n");
        sql.Append("         ls.cost_cents, ls.is_free, ls.modality, ls.neighbourhood_id,\n");
        sql.Append("         ls.next_start_at, ls.next_deadline_at, ls.popularity, ls.published_at, ls.is_drop_in,\n");
        sql.Append("         ls.hero_media_id, ls.hero_alt,\n");
        sql.Append(hasOrigin
            ? "         st_distance(ls.location, " + OriginExpression + ") as distance_m,\n"
            : "         null::double precision as distance_m,\n");
        sql.Append(hasText
            ? "         ts_rank_cd(ls.search_vector, " + TsQuery(query) + ", 32) as text_rank,\n"
            : "         0::real as text_rank,\n");
        sql.Append(query.InterestTokens is { Count: > 0 }
            ? "         (select count(*) from unnest(ls.facets) f where f = any(@interest_tokens)) as interest_overlap\n"
            : "         0 as interest_overlap\n");
        sql.Append("  from opportunity.listing_search ls\n");
        sql.Append("  where ls.tenant_id = @tenant_id and ls.is_published\n");

        // Without an origin no filter depends on the site (facets, times and prices are the
        // listing's), so one row per listing answers the query: no collapsing, and an ordered
        // browse can stop after a page. With one, each listing is shown at its nearest site.
        if (!hasOrigin)
        {
            sql.Append("    and ls.is_primary\n");
        }

        sql.Append(predicates);
        sql.Append("),\n");
        sql.Append("best_site as (\n");
        if (hasOrigin)
        {
            sql.Append("  select distinct on (listing_id) *\n");
            sql.Append("  from matched\n");
            sql.Append("  order by listing_id, distance_m asc nulls last\n");
        }
        else
        {
            sql.Append("  select * from matched\n");
        }

        sql.Append("),\n");
        sql.Append("scored as (\n");
        sql.Append("  select bs.*, ").Append(ScoreExpression(hasOrigin)).Append(" as score\n");
        sql.Append("  from best_site bs\n");
        sql.Append(")\n");
        sql.Append("select s.listing_id, s.site_id, s.slug, s.title, s.summary, s.org_id, s.kind,\n");
        sql.Append("       s.cost_cents, s.is_free, s.modality, s.neighbourhood_id,\n");
        sql.Append("       s.next_start_at, s.next_deadline_at, s.published_at, s.hero_media_id, s.hero_alt,\n");
        sql.Append("       s.distance_m, s.score, s.interest_overlap, s.text_rank, s.popularity,\n");
        sql.Append("       extract(epoch from (s.next_start_at - @as_of)) / 86400.0 as days_until_start\n");
        sql.Append("from scored s\n");

        if (query.After is { } cursor)
        {
            sql.Append("where ").Append(CursorPredicate(query.Sort, hasOrigin)).Append('\n');
            parameters["cursor_value"] = cursor.SortValue;
            parameters["cursor_id"] = cursor.LastId;
        }

        sql.Append("order by ").Append(sort).Append('\n');
        sql.Append("limit @page_size");

        if (hasText)
        {
            BindText(query, parameters);
        }

        if (query.InterestTokens is { Count: > 0 } interests)
        {
            parameters["interest_tokens"] = interests.ToArray();
        }

        if (hasOrigin)
        {
            parameters["origin_lat"] = query.Origin!.Value.Latitude;
            parameters["origin_lon"] = query.Origin!.Value.Longitude;
        }

        return new BuiltQuery(sql.ToString(), parameters);
    }

    /// <summary>
    /// The neighbourhood counts for the map: the search's filters, grouped by neighbourhood, with
    /// online-only rows (no site) apart.
    /// </summary>
    public static BuiltQuery BuildNeighbourhoodCounts(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        (StringBuilder predicates, Dictionary<string, object?> parameters) = Filters(query);
        var sql = new StringBuilder();
        sql.Append("select ls.site_id is null as online, ls.neighbourhood_id,\n");
        sql.Append("       count(distinct ls.listing_id)::int as listings\n");
        sql.Append("from opportunity.listing_search ls\n");
        sql.Append("where ls.tenant_id = @tenant_id and ls.is_published\n");
        sql.Append(predicates);
        sql.Append("group by 1, 2");
        return new BuiltQuery(sql.ToString(), parameters);
    }

    /// <summary>
    /// Whether the search's words, as written, match any listing with the same filters (D113): if
    /// so, the search is by its words; if not, by the words <see cref="BuildCorrection"/> offers. Asked of every listing, not
    /// a page, so the answer doesn't depend on the page size, and the map counts agree with the
    /// results. A probe of a search without text is meaningless, and refused.
    /// </summary>
    public static BuiltQuery BuildWordProbe(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.Text))
        {
            throw new ArgumentException("Only a text search has words to probe.", nameof(query));
        }

        (StringBuilder predicates, Dictionary<string, object?> parameters) = Filters(query);
        var sql = new StringBuilder();
        sql.Append("select exists (\n");
        sql.Append("  select 1 from opportunity.listing_search ls\n");
        sql.Append("  where ls.tenant_id = @tenant_id and ls.is_published\n");
        sql.Append(predicates);
        sql.Append(')');
        return new BuiltQuery(sql.ToString(), parameters);
    }

    /// <summary>
    /// The search's words, each one the catalogue doesn't have replaced by its nearest word that it
    /// does (D197): the one with the highest strict word similarity at <see cref="FuzzyThreshold"/>
    /// (<c>&lt;&lt;%</c>, pinned per transaction by the finder), then the first alphabetically. A
    /// word with none nearby stays as it was. Answers one row: the corrected words, in order, and
    /// whether any changed. Words are split as <c>opportunity.search_words</c> splits the
    /// catalogue's, without its length and number rules: a short word or a number is looked up
    /// as it is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The finder bypasses row-level security, so the tenant is named here, as the leading key of
    /// <c>ix_search_word_trgm</c>. The list holds only words of published listings.
    /// </para>
    /// <para>
    /// Shaped for the planner, each part measured on a list of 16,760 words. The nearest word is
    /// the GiST index's nearest neighbour (<c>&lt;-&gt;&gt;&gt;</c>, the distance
    /// <c>&lt;&lt;%</c> thresholds), tested against the threshold after: filtering by
    /// <c>&lt;&lt;%</c> and sorting by similarity read the whole list, about 22 ms a word. The
    /// words are an array's elements, not <c>regexp_split_to_table</c>'s rows, which the planner
    /// takes for a thousand: the cost that implied switched JIT on, about 185 ms of compiling. And
    /// <c>offset 0</c> keeps the lateral a subquery; pulled up, its lookups ran once for each
    /// aggregate that reads them.
    /// </para>
    /// </remarks>
    public static BuiltQuery BuildCorrection(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.Text))
        {
            throw new ArgumentException("Only a text search has words to correct.", nameof(query));
        }

        const string Sql = """
            select string_agg(c.word, ' ' order by q.n) as corrected, coalesce(bool_or(c.word <> q.w), false) as changed
            from unnest(regexp_split_to_array(lower(@text), '[[:space:][:punct:]]+')) with ordinality as q(w, n)
            cross join lateral (
              select coalesce(
                (select s.word from opportunity.search_word s where s.tenant_id = @tenant_id and s.word = q.w),
                (select near.word from (
                   select s.word from opportunity.search_word s
                    where s.tenant_id = @tenant_id
                    order by s.word <->>> q.w, s.word
                    limit 1) near
                  where q.w <<% near.word),
                q.w) as word
              offset 0
            ) c
            where q.w <> ''
            """;
        return new BuiltQuery(Sql, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tenant_id"] = query.TenantId,
            ["text"] = query.Text.Trim(),
        });
    }

    /// <summary>The filters' predicates and every value they bind, for a statement over the search table.</summary>
    private static (StringBuilder Predicates, Dictionary<string, object?> Parameters) Filters(SearchQuery query)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal) { ["tenant_id"] = query.TenantId };
        var predicates = new StringBuilder();
        AddFilterPredicates(query, predicates, parameters);
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            BindText(query, parameters);
        }

        if (query.Origin is not null)
        {
            parameters["origin_lat"] = query.Origin!.Value.Latitude;
            parameters["origin_lon"] = query.Origin!.Value.Longitude;
        }

        return (predicates, parameters);
    }

    /// <summary>The text and its full-text configuration.</summary>
    private static void BindText(SearchQuery query, Dictionary<string, object?> parameters)
    {
        parameters["text"] = query.Text!.Trim();
        if (!query.TextInEveryLanguage)
        {
            parameters["ts_config"] = query.TextSearchConfig;
        }
    }

    /// <summary>
    /// The words as a <c>tsquery</c>: in the query's configuration or, when it asks, as any of the
    /// catalogue's languages reads them (D197). That is one <c>tsquery</c> whose alternatives are
    /// each configuration's, so <c>ix_ls_fts</c> still serves it. The configurations are the
    /// locales' own constants, never a caller's value.
    /// </summary>
    private static string TsQuery(SearchQuery query) =>
        query.TextInEveryLanguage ? EveryLanguageTsQuery : "websearch_to_tsquery(@ts_config::regconfig, @text)";

    private static readonly string EveryLanguageTsQuery = "(" + string.Join(" || ",
        Locale.Supported.Select(l => l.TextSearchConfig).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(c => $"websearch_to_tsquery('{c}'::regconfig, @text)")) + ")";

    private static void AddFilterPredicates(SearchQuery query, StringBuilder predicates, Dictionary<string, object?> parameters)
    {
        if (query.Kinds is { Count: > 0 } kinds)
        {
            predicates.Append("    and ls.kind = any(@kinds)\n");
            parameters["kinds"] = kinds.ToArray();
        }

        if (query.OrganisationId is { } organisation)
        {
            predicates.Append("    and ls.org_id = @org_id\n");
            parameters["org_id"] = organisation;
        }

        if (query.ListingIds is { } listingIds)
        {
            // An empty list matches nothing, rather than everything.
            predicates.Append("    and ls.listing_id = any(@listing_ids)\n");
            parameters["listing_ids"] = listingIds.ToArray();
        }

        if (query.AllFacets is { Count: > 0 } all)
        {
            predicates.Append("    and ls.facets @> @facets_all\n");
            parameters["facets_all"] = all.ToArray();
        }

        if (query.AnyFacets is { Count: > 0 } any)
        {
            predicates.Append("    and ls.facets && @facets_any\n");
            parameters["facets_any"] = any.ToArray();
        }

        if (query.WindowStart is { } from && query.WindowEnd is { } to)
        {
            predicates.Append("    and ls.session_window && tstzrange(@window_start, @window_end)\n");
            parameters["window_start"] = from;
            parameters["window_end"] = to;
        }

        if (query.FreeOnly)
        {
            predicates.Append("    and ls.is_free\n");
        }
        else if (query.MaxCostCents is { } maxCost)
        {
            predicates.Append("    and ls.cost_cents <= @max_cost_cents\n");
            parameters["max_cost_cents"] = maxCost;
        }

        if (query.Origin is { } origin && query.Radius is { } radius)
        {
            // Not st_dwithin: PostGIS estimates the function call itself as selecting almost
            // nothing, which multiplies every estimate above it down to one row. A box the
            // planner estimates well (and the geo index serves) does the narrowing, and the
            // exact spheroid distance decides. See docs/plan/03, "Measured plans".
            (double west, double south, double east, double north) = BoundingBox(origin, radius);
            predicates.Append("    and ls.location && st_makeenvelope(@box_west, @box_south, @box_east, @box_north, 4326)::geography\n");
            predicates.Append("    and st_distance(ls.location, " + OriginExpression + ") <= @radius_m\n");
            parameters["box_west"] = west;
            parameters["box_south"] = south;
            parameters["box_east"] = east;
            parameters["box_north"] = north;
            parameters["radius_m"] = radius.Metres;
        }

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            // Full text, always: a misspelt search arrives here already corrected (D197).
            predicates.Append("    and ls.search_vector @@ ").Append(TsQuery(query)).Append('\n');
        }
    }

    /// <summary>
    /// A latitude/longitude box that contains the circle, with room to spare: a degree of
    /// longitude narrows away from the equator, and a geography box's edges are great circles,
    /// which bow slightly poleward. One percent plus fifty metres covers both at any radius
    /// the finder allows (<see cref="Distance.MaxSearchRadiusMetres"/>) below the polar circles.
    /// The box is clamped at ±180°: a tenant whose area crossed the antimeridian would need it
    /// split in two, and none does.
    /// </summary>
    internal static (double West, double South, double East, double North) BoundingBox(Coordinate origin, Distance radius)
    {
        const double MetresPerDegree = 111_320;
        double reach = (radius.Metres * 1.01) + 50;
        double dLat = reach / MetresPerDegree;
        double dLon = reach / (MetresPerDegree * Math.Max(Math.Cos(origin.Latitude * Math.PI / 180), 0.01));
        return (
            Math.Max(origin.Longitude - dLon, -180),
            Math.Max(origin.Latitude - dLat, -90),
            Math.Min(origin.Longitude + dLon, 180),
            Math.Min(origin.Latitude + dLat, 90));
    }

    private static string ScoreExpression(bool hasOrigin)
    {
        string distance = hasOrigin
            ? "case when distance_m is null then 0.5 else exp(-distance_m / 4000.0) end"
            : "0.5";

        return string.Create(CultureInfo.InvariantCulture,
            $"round((0.45 * least(text_rank * 4.0, 1.0)" +
            $" + 0.20 * ({distance})" +
            $" + 0.15 * (case when next_start_at is null then 0.3" +
            $" else exp(-greatest(extract(epoch from (next_start_at - @as_of)) / 86400.0, 0) / 30.0) end)" +
            $" + 0.12 * least(interest_overlap / 3.0, 1.0)" +
            $" + 0.08 * least(popularity / 100.0, 1.0))::numeric, 6)");
    }

    /// <summary>
    /// The ORDER BY for a sort. The id direction is part of the sort, so a
    /// keyset comparison on the pair is total and stable.
    /// </summary>
    private static string SortClause(SearchSort sort, bool hasOrigin) => sort switch
    {
        SearchSort.Soonest => "s.next_start_at asc, s.listing_id asc",
        SearchSort.Nearest when hasOrigin => "s.distance_m asc nulls last, s.listing_id asc",
        SearchSort.Newest => "s.published_at desc, s.listing_id desc",
        _ => "s.score desc, s.listing_id desc",
    };

    /// <summary>The keyset predicate for a sort. Must match <see cref="SortClause"/> exactly.</summary>
    private static string CursorPredicate(SearchSort sort, bool hasOrigin) => sort switch
    {
        SearchSort.Soonest => "s.next_start_at is not null and (s.next_start_at, s.listing_id) > (@cursor_value::timestamptz, @cursor_id::uuid)",
        SearchSort.Nearest when hasOrigin => "s.distance_m is not null and (s.distance_m, s.listing_id) > (@cursor_value::double precision, @cursor_id::uuid)",
        SearchSort.Newest => "(s.published_at, s.listing_id) < (@cursor_value::timestamptz, @cursor_id::uuid)",
        _ => "(s.score, s.listing_id) < (@cursor_value::numeric, @cursor_id::uuid)",
    };
}

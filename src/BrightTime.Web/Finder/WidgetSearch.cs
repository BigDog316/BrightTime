using System.Globalization;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Widgets;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Search;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Paging;

namespace BrightTime.Web.Finder;

/// <summary>
/// What a widget's presets ask of the finder (D150 to D152): its search, with what a reader typed where
/// the widget leaves a filter open, or its collection. The widget's frame and its calendar feed both
/// come here.
/// </summary>
public static class WidgetSearch
{
    /// <summary>The search a widget's presets make, with the reader's words, age and "free" where the widget doesn't fix them.</summary>
    public static async Task<FinderRequestParse> ParseAsync(
        WidgetView widget, string? q, string? age, string? free, string? after, ITenantContext tenant, IGeographyQueries geography, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(widget);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(geography);

        WidgetPresets p = widget.Presets;
        Dictionary<string, string[]> values = new(StringComparer.Ordinal);
        void Add(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                values[key] = [value];
            }
        }

        Add("q", q);
        Add("age", p.Age is { } fixedAge ? fixedAge.ToString(CultureInfo.InvariantCulture) : age);
        Add("free", p.FreeOnly ? "1" : free);
        Add("after", after);
        if (p.Kinds is { Count: > 0 } kinds)
        {
            values["kind"] = [.. kinds];
        }

        FinderRequestParse parse = FinderRequestParser.Parse(values, tenant.TenantId.Value, tenant.Locale);
        if (parse.Query is not { } query)
        {
            return parse;
        }

        if (p.Categories is { Count: > 0 } categories)
        {
            query = query with { AnyFacets = [.. categories.Select(c => "cat:" + c)] };
        }

        if (p.Neighbourhood is { } code
            && (await geography.GetNeighbourhoodListAsync(tenant.Locale.Code, ct).ConfigureAwait(false)).FirstOrDefault(n => n.Code == code) is { } hood)
        {
            query = query with { AllFacets = [.. query.AllFacets ?? [], ListingFacets.NeighbourhoodToken(hood.Id)] };
        }

        return parse with { Query = query };
    }

    /// <summary>
    /// What a calendar or a map widget shows: its collection, or else its search presets, with a
    /// reader's cursor when there is one. Null when its collection is gone.
    /// </summary>
    public static async Task<SearchQuery?> QueryAsync(
        WidgetView widget, ITenantContext tenant, IGeographyQueries geography, ICurationQueries curation, string? after = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(widget);
        if (widget.Presets.Collection is { } slug)
        {
            SearchQuery? query = (await CollectionAsync(slug, tenant, curation, ct).ConfigureAwait(false))?.Query;
            return query is not null && Cursor.TryDecode(after, out Cursor cursor) ? query with { After = cursor } : query;
        }

        return (await ParseAsync(widget, null, null, null, after, tenant, geography, ct).ConfigureAwait(false)).Query;
    }

    /// <summary>A published collection and the finder query for its listings, or null when there's none at that slug.</summary>
    public static async Task<(CollectionView Collection, SearchQuery Query)?> CollectionAsync(
        string? slug, ITenantContext tenant, ICurationQueries curation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(curation);
        if (string.IsNullOrWhiteSpace(slug) || await curation.GetCollectionAsync(slug, tenant.Locale.Code, ct).ConfigureAwait(false) is not { } collection)
        {
            return null;
        }

        return (collection, new SearchQuery { TenantId = tenant.TenantId.Value, ListingIds = [.. collection.Entries.Select(e => e.ListingId)] });
    }
}

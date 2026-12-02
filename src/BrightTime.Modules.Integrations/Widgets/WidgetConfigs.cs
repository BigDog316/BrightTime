using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Text;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Integrations.Widgets;

/// <summary>What a widget shows (D150, <c>ck_widget_kind</c>). The calendar is D151's, the map D152's.</summary>
public static class WidgetKinds
{
    public const string Search = "search";
    public const string Collection = "collection";
    public const string Listing = "single_listing";

    /// <summary>The coming sessions, day by day, of a collection or of what its search presets find (D151).</summary>
    public const string Calendar = "calendar";

    /// <summary>The county's neighbourhoods with how many listings each has, of a collection or of its search presets (D152).</summary>
    public const string Map = "map";

    public static readonly string[] Built = [Search, Collection, Listing, Calendar, Map];

    /// <summary>The kinds that show a collection when they name one, and otherwise their search presets'.</summary>
    public static bool OfCollectionOrSearch(string kind) => kind is Calendar or Map;
}

/// <summary>
/// What a widget is fixed to. A search widget: categories (any of), a neighbourhood, an age, free
/// only, kinds of listing. A collection widget: the collection. A listing widget: the listing.
/// </summary>
public sealed record WidgetPresets(
    IReadOnlyList<string>? Categories = null,
    string? Neighbourhood = null,
    int? Age = null,
    bool FreeOnly = false,
    IReadOnlyList<string>? Kinds = null,
    string? Collection = null,
    string? Listing = null);

/// <summary>What an organiser writes about a widget.</summary>
public sealed record WidgetInput(
    Guid? ClientId, string? Label, string? Kind, WidgetPresets? Presets, string? Accent, string? Locale, IReadOnlyList<string>? AllowedOrigins);

/// <summary>A widget as its organisers see it, and as the embed page reads it.</summary>
public sealed record WidgetView(
    Guid Id, string Key, Guid ClientId, string ClientName, bool ClientLive, string Label, string Kind, WidgetPresets Presets,
    string? Accent, string? Locale, IReadOnlyList<string> AllowedOrigins, bool IsEnabled, DateTimeOffset CreatedAt);

/// <summary>A <c>widget_config</c> row as read, its JSON as text.</summary>
public sealed record WidgetRow(
    Guid Id, string Key, Guid ClientId, string Label, string Kind, string Presets, string Theme, string[] AllowedOrigins, bool IsEnabled, DateTimeOffset CreatedAt);

/// <summary>
/// Embeddable widgets (D150, <c>integration.widget_config</c>): a search with preset filters, a
/// curated collection, one listing, a calendar (D151) or a map (D152), which a partner's page shows in an iframe from the
/// county's website. Each belongs to a public API client and is shown only while that client is
/// live; it may be framed only by the sites it lists. Organisers with <c>api_clients.manage</c>
/// make and change them; every change is audited.
/// </summary>
public sealed class WidgetConfigs(
    IntegrationsDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock, IApiClientDirectory clients,
    ITaxonomyQueries taxonomy, IGeographyQueries geography, ICurationQueries curation, IListingDetails listings)
{
    public const string Created = "integration.widget.created";
    public const string Changed = "integration.widget.changed";

    public const int MaxOrigins = 20;
    public const int MaxLabel = 120;
    public const int MaxCategories = 10;
    public const int MinAge = 0;
    public const int MaxAge = 30;

    /// <summary>The contrast an accent needs against white, as text and as a button's ground (WCAG 1.4.3).</summary>
    public const double MinContrast = 4.5;

    public static readonly string[] ListingKinds = ["program", "event", "job", "resource"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    private const string Columns =
        """
        select id as "Id", widget_key::text as "Key", api_client_id as "ClientId", label as "Label", widget_kind as "Kind",
               preset_filters::text as "Presets", theme::text as "Theme", allowed_origins as "AllowedOrigins", is_enabled as "IsEnabled",
               created_at as "CreatedAt"
          from integration.widget_config
        """;

    public async Task<IReadOnlyList<WidgetView>> ListAsync(CancellationToken cancellationToken = default)
    {
        List<WidgetRow> rows = await db.InTransactionAsync(ct =>
            db.Database.SqlQueryRaw<WidgetRow>(Columns + " order by label").ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        Dictionary<Guid, ApiClientSummary> byId = (await clients.ListClientsAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(c => c.Id);
        return [.. rows.Select(r => View(r, byId.GetValueOrDefault(r.ClientId)))];
    }

    public async Task<WidgetView?> FindAsync(Guid id, CancellationToken cancellationToken = default)
    {
        WidgetRow? row = await db.InTransactionAsync(ct =>
            db.Database.SqlQueryRaw<WidgetRow>(Columns + " where id = {0}", id).FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        return row is null ? null : View(row, await clients.FindClientAsync(row.ClientId, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The widget a key names, if it's enabled and its client is live; what the embed page shows.</summary>
    public async Task<WidgetView?> FindLiveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 13)
        {
            return null;
        }

        WidgetRow? row = await db.InTransactionAsync(ct =>
            db.Database.SqlQueryRaw<WidgetRow>(Columns + " where widget_key = {0} and is_enabled", key).FirstOrDefaultAsync(ct), cancellationToken).ConfigureAwait(false);
        if (row is null || await clients.FindClientAsync(row.ClientId, cancellationToken).ConfigureAwait(false) is not { IsLive: true } client)
        {
            return null;
        }

        return View(row, client);
    }

    public async Task<Result<WidgetView>> CreateAsync(WidgetInput input, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        Result<Checked> valid = await CheckAsync(input, cancellationToken).ConfigureAwait(false);
        if (!valid.IsSuccess)
        {
            return Result<WidgetView>.Failure(valid.Error!);
        }

        Checked c = valid.Value;
        Guid id = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        string key = "w" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into integration.widget_config (id, tenant_id, api_client_id, widget_key, label, widget_kind, preset_filters, theme,
                                                        allowed_origins, is_enabled, created_at, created_by, updated_at)
                 values ({id}, {tenantId}, {c.ClientId}, {key}, {c.Label}, {c.Kind}, {c.Presets}::jsonb, {c.Theme}::jsonb, {c.Origins}, true, {now}, {by}, {now})
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Created, id, ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);
        return Result<WidgetView>.Success((await FindAsync(id, cancellationToken).ConfigureAwait(false))!);
    }

    /// <summary>Changes everything about a widget but its key, which partners' pages carry.</summary>
    public async Task<Result> SaveAsync(Guid id, WidgetInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        Result<Checked> valid = await CheckAsync(input, cancellationToken).ConfigureAwait(false);
        if (!valid.IsSuccess)
        {
            return Result.Failure(valid.Error!);
        }

        Checked c = valid.Value;
        DateTimeOffset now = clock.StoredNow();
        return await ChangeAsync(id, ct => db.Database.ExecuteSqlAsync(
            $"""
             update integration.widget_config
                set api_client_id = {c.ClientId}, label = {c.Label}, widget_kind = {c.Kind}, preset_filters = {c.Presets}::jsonb, theme = {c.Theme}::jsonb,
                    allowed_origins = {c.Origins}, updated_at = {now}
              where id = {id}
             """, ct), cancellationToken).ConfigureAwait(false);
    }

    public Task<Result> SetEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        return ChangeAsync(id, ct => db.Database.ExecuteSqlAsync(
            $"update integration.widget_config set is_enabled = {enabled}, updated_at = {now} where id = {id}", ct), cancellationToken,
            ("enabled", enabled ? "true" : "false"));
    }

    /// <summary>How an accent reads against white: (L1 + 0.05) / (L2 + 0.05), from 1 to 21.</summary>
    public static double ContrastWithWhite(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        int rgb = int.Parse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        static double Channel(int value)
        {
            double c = value / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        double luminance = (0.2126 * Channel((rgb >> 16) & 0xff)) + (0.7152 * Channel((rgb >> 8) & 0xff)) + (0.0722 * Channel(rgb & 0xff));
        return 1.05 / (luminance + 0.05);
    }

    private sealed record Checked(Guid ClientId, string Label, string Kind, string Presets, string Theme, string[] Origins);

    private sealed record Theme(string? Accent = null, string? Locale = null);

    private async Task<Result<Checked>> CheckAsync(WidgetInput input, CancellationToken ct)
    {
        static Result<Checked> No(string code, string message, IReadOnlyDictionary<string, object>? arguments = null) =>
            Result<Checked>.Failure(Error.Validation(code, message, arguments: arguments));

        if (input.ClientId is not { } clientId || await clients.FindClientAsync(clientId, ct).ConfigureAwait(false) is not { IsLive: true })
        {
            return No("widget.client", "Choose a live API key for the widget to belong to.");
        }

        if (input.Label?.Trim() is not { Length: > 0 and <= MaxLabel } label)
        {
            return No("widget.label", "Give the widget a title, up to 120 characters: it's what the frame is called for screen readers.");
        }

        if (input.Kind is not { } kind || !WidgetKinds.Built.Contains(kind, StringComparer.Ordinal))
        {
            return No("widget.kind", "Choose a search, a collection, one listing, a calendar or a map.");
        }

        string locale = tenant.Locale.Code;
        WidgetPresets given = input.Presets ?? new WidgetPresets();
        WidgetPresets presets;

        // A calendar or a map shows a collection when it names one, and otherwise its search presets'.
        bool ofCollection = kind == WidgetKinds.Collection || (WidgetKinds.OfCollectionOrSearch(kind) && !string.IsNullOrWhiteSpace(given.Collection));
        if (kind == WidgetKinds.Search || (WidgetKinds.OfCollectionOrSearch(kind) && !ofCollection))
        {
            string[] categories = [.. (given.Categories ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.Ordinal)];
            if (categories.Length > MaxCategories)
            {
                return No("widget.categories", "Choose up to 10 categories from the list.");
            }

            if (categories.Length > 0)
            {
                HashSet<string> known = [.. (await taxonomy.GetVocabularyAsync("category", locale, ct).ConfigureAwait(false)).Select(t => t.Code)];
                if (categories.Any(c => !known.Contains(c)))
                {
                    return No("widget.categories", "Choose up to 10 categories from the list.");
                }
            }

            string? hood = given.Neighbourhood?.Trim() is { Length: > 0 } h ? h : null;

            // The map is how its readers choose a neighbourhood, so it can't be fixed to one.
            if (hood is not null && kind == WidgetKinds.Map)
            {
                return No("widget.map_neighbourhood", "A map lets its readers choose the neighbourhood: leave the neighbourhood as anywhere.");
            }

            if (hood is not null && !(await geography.GetNeighbourhoodListAsync(locale, ct).ConfigureAwait(false)).Any(n => n.Code == hood))
            {
                return No("widget.neighbourhood", "Choose a neighbourhood from the list.");
            }

            if (given.Age is { } age && age is < MinAge or > MaxAge)
            {
                return No("widget.age", "An age from 0 to 30.");
            }

            string[] kinds = [.. (given.Kinds ?? []).Distinct(StringComparer.Ordinal)];
            if (kinds.Any(k => !ListingKinds.Contains(k, StringComparer.Ordinal)))
            {
                return No("widget.kinds", "Choose kinds of listing from the list.");
            }

            presets = new WidgetPresets(categories.Length == 0 ? null : categories, hood, given.Age, given.FreeOnly, kinds.Length == 0 ? null : kinds);
        }
        else if (ofCollection)
        {
            if (given.Collection?.Trim() is not { Length: > 0 and <= Slug.MaxLength } slug
                || await curation.GetCollectionAsync(slug, locale, ct).ConfigureAwait(false) is null)
            {
                return No("widget.collection", "Choose a published collection.");
            }

            presets = new WidgetPresets(Collection: slug);
        }
        else
        {
            if (given.Listing?.Trim() is not { Length: > 0 and <= Slug.MaxLength } slug
                || await listings.GetPublishedAsync(tenant.TenantId, slug, locale, ct).ConfigureAwait(false) is null)
            {
                return No("widget.listing", "Give the web address name of a published listing (what follows /listings/).");
            }

            presets = new WidgetPresets(Listing: slug);
        }

        string? accent = input.Accent?.Trim() is { Length: > 0 } a ? a.ToLowerInvariant() : null;
        if (accent is not null)
        {
            if (accent.Length != 7 || accent[0] != '#' || accent.AsSpan(1).ContainsAnyExcept("0123456789abcdef".AsSpan()))
            {
                return No("widget.accent", "An accent colour like #1f5fae.");
            }

            double contrast = ContrastWithWhite(accent);
            if (contrast < MinContrast)
            {
                return No("widget.accent_contrast", $"That colour is too light to read against white ({Math.Round(contrast, 1)}:1): choose a darker one (4.5:1 at least).",
                    new Dictionary<string, object>(StringComparer.Ordinal) { ["ratio"] = Math.Round(contrast, 1) });
            }
        }

        string? language = input.Locale?.Trim() is { Length: > 0 } l ? l : null;
        if (language is not null && !Locale.TryFromCode(language, out _))
        {
            return No("widget.locale", "Choose one of the site's languages, or the reader's own.");
        }

        string[] origins = [.. (input.AllowedOrigins ?? []).Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => WebOrigin.Normalise(o) ?? "").Distinct(StringComparer.Ordinal)];
        if (origins.Length is 0 or > MaxOrigins || origins.Any(o => o.Length == 0))
        {
            return No("widget.origins", $"List the sites it may be shown on: 1 to {MaxOrigins}, each like https://library.example.org.",
                new Dictionary<string, object>(StringComparer.Ordinal) { ["max"] = MaxOrigins });
        }

        return Result<Checked>.Success(new Checked(
            clientId, label, kind, JsonSerializer.Serialize(presets, Json), JsonSerializer.Serialize(new Theme(accent, language), Json), origins));
    }

    private Task<Result> ChangeAsync(Guid id, Func<CancellationToken, Task<int>> change, CancellationToken cancellationToken, params (string Key, string Value)[] detail) =>
        db.InTransactionAsync(async ct =>
        {
            if (await change(ct).ConfigureAwait(false) == 0)
            {
                return Result.Failure(Error.NotFound("widget.not_found", "There's no such widget."));
            }

            await AuditAsync(Changed, id, ct, detail).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    private static WidgetView View(WidgetRow r, ApiClientSummary? client)
    {
        Theme theme = JsonSerializer.Deserialize<Theme>(r.Theme, Json) ?? new Theme();
        return new WidgetView(
            r.Id, r.Key, r.ClientId, client?.Name ?? "", client?.IsLive == true, r.Label, r.Kind,
            JsonSerializer.Deserialize<WidgetPresets>(r.Presets, Json) ?? new WidgetPresets(), theme.Accent, theme.Locale, r.AllowedOrigins, r.IsEnabled, r.CreatedAt);
    }

    private Task AuditAsync(string action, Guid id, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "widget",
            SubjectIds = [id],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// Widgets from the API (D150). The county's organiser makes a search widget under a live key,
/// with a category, free only and an accent; anyone reads its settings and where its frame lives;
/// switched off, or its key revoked, it's gone. A collection and a listing widget take a published
/// one; a widget's settings are checked: a category or neighbourhood not in the lists, an accent
/// too light against white, no sites, a key that isn't live. A family adult can't manage them.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class WidgetApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";
    private const string Site = "https://library.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private async Task<HttpClient> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        (await JsonAsync(response, status)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);

    private static async Task<Guid> ClientAsync(HttpClient organiser, string name)
    {
        JsonElement issued = await JsonAsync(await organiser.PostAsJsonAsync(new Uri("api/v1/organiser/api-clients", UriKind.Relative),
            new { name, scopes = new[] { "listings.read" }, ratePerMinute = 60 }, Ct), HttpStatusCode.Created);
        return issued.GetProperty("client").GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> MakeAsync(HttpClient organiser, object body) =>
        organiser.PostAsJsonAsync(new Uri("api/v1/organiser/widgets", UriKind.Relative), body, Ct);

    private Task<HttpResponseMessage> BootstrapAsync(string key)
    {
        HttpClient anonymous = api.Client();
        return anonymous.GetAsync(new Uri($"api/v1/public/widgets/{key}", UriKind.Relative), Ct);
    }

    [Fact]
    public async Task A_search_widget_is_made_read_by_anyone_and_gone_when_off_or_its_key_revoked()
    {
        RequireDatabase();
        HttpClient organiser = await SignedInAsync(Organiser);
        Guid client = await ClientAsync(organiser, "Library " + ApiFixture.Letters());
        string category = await api.ScalarAsync<string>("select code::text from platform.taxonomy_term where vocabulary = 'category' and is_active order by code limit 1");

        JsonElement made = await JsonAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "Programs at the library",
            kind = "search",
            presets = new { categories = new[] { category }, freeOnly = true, kinds = new[] { "program" } },
            accent = "#1F5FAE",
            locale = "es",
            allowedOrigins = new[] { Site + "/", "https://branch.example.org" },
        }), HttpStatusCode.Created);
        Guid id = made.GetProperty("id").GetGuid();
        string key = made.GetProperty("key").GetString()!;
        key.ShouldMatch("^w[0-9a-f]{12}$");
        made.GetProperty("accent").GetString().ShouldBe("#1f5fae");
        made.GetProperty("allowedOrigins").EnumerateArray().Select(o => o.GetString()).ShouldBe([Site, "https://branch.example.org"]);
        (await api.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'integration.widget.created' and @id = any(subject_ids)", ("id", id))).ShouldBe(1);

        JsonElement boot = await JsonAsync(await BootstrapAsync(key));
        boot.GetProperty("kind").GetString().ShouldBe("search");
        boot.GetProperty("presets").GetProperty("categories")[0].GetString().ShouldBe(category);
        boot.GetProperty("presets").GetProperty("freeOnly").GetBoolean().ShouldBeTrue();
        boot.GetProperty("embedUrl").GetString().ShouldEndWith($"/embed/{key}?lang=es");
        boot.GetProperty("scriptUrl").GetString().ShouldEndWith("/embed.js");
        boot.TryGetProperty("clientId", out _).ShouldBeFalse();

        (await organiser.PostAsync(new Uri($"api/v1/organiser/widgets/{id}/disable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await BootstrapAsync(key)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await organiser.PostAsync(new Uri($"api/v1/organiser/widgets/{id}/enable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await BootstrapAsync(key)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await organiser.PostAsync(new Uri($"api/v1/organiser/api-clients/{client}/revoke", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await BootstrapAsync(key)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        JsonElement listed = await JsonAsync(await organiser.GetAsync(new Uri("api/v1/organiser/widgets", UriKind.Relative), Ct));
        JsonElement row = listed.EnumerateArray().Single(w => w.GetProperty("id").GetGuid() == id);
        row.GetProperty("clientLive").GetBoolean().ShouldBeFalse();
        (await BootstrapAsync("w000000000000")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_collection_and_a_listing_widget_take_published_ones_and_settings_are_checked()
    {
        RequireDatabase();
        HttpClient organiser = await SignedInAsync(Organiser);
        Guid client = await ClientAsync(organiser, "Parks " + ApiFixture.Letters());
        string collection = await api.ScalarAsync<string>("select slug::text from opportunity.collection where status = 'published' order by slug limit 1");
        string listing = await api.ScalarAsync<string>("select slug::text from opportunity.listing where status = 'published' order by slug limit 1");

        JsonElement byCollection = await JsonAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "This summer",
            kind = "collection",
            presets = new { collection, freeOnly = true },
            allowedOrigins = new[] { Site },
        }), HttpStatusCode.Created);
        byCollection.GetProperty("presets").GetProperty("collection").GetString().ShouldBe(collection);
        byCollection.GetProperty("presets").GetProperty("freeOnly").GetBoolean().ShouldBeFalse();
        Guid id = byCollection.GetProperty("id").GetGuid();

        JsonElement byListing = await JsonAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "Our club",
            kind = "single_listing",
            presets = new { listing },
            allowedOrigins = new[] { Site },
        }), HttpStatusCode.Created);
        byListing.GetProperty("presets").GetProperty("listing").GetString().ShouldBe(listing);

        (await organiser.PutAsJsonAsync(new Uri($"api/v1/organiser/widgets/{id}", UriKind.Relative), new
        {
            clientId = client,
            label = "This autumn",
            kind = "single_listing",
            presets = new { listing },
            allowedOrigins = new[] { Site },
        }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        JsonElement changed = await JsonAsync(await BootstrapAsync(byCollection.GetProperty("key").GetString()!));
        changed.GetProperty("label").GetString().ShouldBe("This autumn");
        changed.GetProperty("kind").GetString().ShouldBe("single_listing");

        // A calendar (D151): of a collection, which then keeps only that; or of its search presets.
        JsonElement calendar = await JsonAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "Coming up",
            kind = "calendar",
            presets = new { collection, freeOnly = true },
            allowedOrigins = new[] { Site },
        }), HttpStatusCode.Created);
        calendar.GetProperty("presets").GetProperty("collection").GetString().ShouldBe(collection);
        calendar.GetProperty("presets").GetProperty("freeOnly").GetBoolean().ShouldBeFalse();
        JsonElement searchCalendar = await JsonAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "Free, coming up",
            kind = "calendar",
            presets = new { freeOnly = true, age = 12 },
            allowedOrigins = new[] { Site },
        }), HttpStatusCode.Created);
        searchCalendar.GetProperty("presets").GetProperty("freeOnly").GetBoolean().ShouldBeTrue();
        searchCalendar.GetProperty("presets").GetProperty("age").GetInt32().ShouldBe(12);
        await ProblemAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "Gone",
            kind = "calendar",
            presets = new { collection = "no-such-collection" },
            allowedOrigins = new[] { Site },
        }), HttpStatusCode.BadRequest, "widget.collection");

        // A map (D152) likewise, but its readers choose the neighbourhood, so it can't fix one.
        JsonElement map = await JsonAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "Near you",
            kind = "map",
            presets = new { collection, age = 9 },
            allowedOrigins = new[] { Site },
        }), HttpStatusCode.Created);
        map.GetProperty("presets").GetProperty("collection").GetString().ShouldBe(collection);
        (map.GetProperty("presets").TryGetProperty("age", out JsonElement mapAge) && mapAge.ValueKind != JsonValueKind.Null).ShouldBeFalse();
        JsonElement searchMap = await JsonAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "Free near you",
            kind = "map",
            presets = new { freeOnly = true, kinds = new[] { "program" } },
            allowedOrigins = new[] { Site },
        }), HttpStatusCode.Created);
        searchMap.GetProperty("kind").GetString().ShouldBe("map");
        searchMap.GetProperty("presets").GetProperty("freeOnly").GetBoolean().ShouldBeTrue();
        await ProblemAsync(await MakeAsync(organiser, new
        {
            clientId = client,
            label = "One place",
            kind = "map",
            presets = new { neighbourhood = "anywhere-at-all" },
            allowedOrigins = new[] { Site },
        }), HttpStatusCode.BadRequest, "widget.map_neighbourhood");

        object Search(object presets, string? accent = null, string[]? origins = null) =>
            new { clientId = client, label = "Search", kind = "search", presets, accent, allowedOrigins = origins ?? [Site] };
        await ProblemAsync(await MakeAsync(organiser, Search(new { categories = new[] { "not-a-category" } })), HttpStatusCode.BadRequest, "widget.categories");
        await ProblemAsync(await MakeAsync(organiser, Search(new { neighbourhood = "nowhere" })), HttpStatusCode.BadRequest, "widget.neighbourhood");
        await ProblemAsync(await MakeAsync(organiser, Search(new { age = 40 })), HttpStatusCode.BadRequest, "widget.age");
        await ProblemAsync(await MakeAsync(organiser, Search(new { }, accent: "blue")), HttpStatusCode.BadRequest, "widget.accent");
        HttpResponseMessage light = await MakeAsync(organiser, Search(new { }, accent: "#ffcc00"));
        JsonElement lightProblem = await JsonAsync(light, HttpStatusCode.BadRequest);
        lightProblem.GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:widget.accent_contrast");
        lightProblem.GetProperty("ratio").GetDouble().ShouldBeLessThan(4.5);
        await ProblemAsync(await MakeAsync(organiser, Search(new { }, origins: [])), HttpStatusCode.BadRequest, "widget.origins");
        await ProblemAsync(await MakeAsync(organiser, Search(new { }, origins: ["http://library.example.org"])), HttpStatusCode.BadRequest, "widget.origins");
        await ProblemAsync(await MakeAsync(organiser, new { clientId = client, label = "Ticker", kind = "ticker", allowedOrigins = new[] { Site } }), HttpStatusCode.BadRequest, "widget.kind");
        await ProblemAsync(await MakeAsync(organiser, new { clientId = client, label = "Gone", kind = "collection", presets = new { collection = "no-such-collection" }, allowedOrigins = new[] { Site } }),
            HttpStatusCode.BadRequest, "widget.collection");
        await ProblemAsync(await MakeAsync(organiser, new { clientId = Guid.NewGuid(), label = "Whose", kind = "search", allowedOrigins = new[] { Site } }), HttpStatusCode.BadRequest, "widget.client");

        HttpClient family = await SignedInAsync(await api.NewAdultAsync());
        await ProblemAsync(await family.GetAsync(new Uri("api/v1/organiser/widgets", UriKind.Relative), Ct), HttpStatusCode.Forbidden, "widget.forbidden");
        await ProblemAsync(await MakeAsync(family, Search(new { })), HttpStatusCode.Forbidden, "widget.forbidden");
    }
}

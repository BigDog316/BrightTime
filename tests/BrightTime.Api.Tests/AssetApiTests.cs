using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// The asset inventory from the API (D137): programme staff are refused; the county's organiser
/// enters an asset and imports a CSV, verifies one, and merges the other into it; the public list
/// shows only verified assets, by neighbourhood code, refusing a kind or neighbourhood there isn't.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class AssetApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private static string Deg(double d) => d.ToString("0.000000", CultureInfo.InvariantCulture);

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

    [Fact]
    public async Task The_county_enters_imports_verifies_and_merges_assets_and_anyone_lists_the_verified()
    {
        RequireDatabase();
        string suffix = ApiFixture.Letters();
        var hood = await api.ScalarAsync<string>(
            "select code::text || '|' || st_y(st_pointonsurface(boundary::geometry)) || '|' || st_x(st_pointonsurface(boundary::geometry)) from platform.neighbourhood where tenant_id = @t and kind = 'neighbourhood' and boundary is not null order by code limit 1",
            ("t", api.Data.TenantId));
        string[] parts = hood.Split('|');
        (string code, double lat, double lon) = (parts[0], double.Parse(parts[1], CultureInfo.InvariantCulture), double.Parse(parts[2], CultureInfo.InvariantCulture));

        var org = api.Data.Organisations.Where(o => o.Status == "approved" && api.Data.Users.Any(u => u.Email == $"staff@{o.Slug}.example.org"))
            .OrderBy(o => o.Slug, StringComparer.Ordinal).First();
        using HttpClient staff = await SignedInAsync($"staff@{org.Slug}.example.org");
        var body = new { kind = "pool", name = "Lakeside Pool " + suffix, latitude = lat, longitude = lon, locality = "Kettle" };
        await ProblemAsync(await staff.PostAsJsonAsync("api/v1/organiser/assets", body, Ct), HttpStatusCode.Forbidden, "assets.forbidden");

        using HttpClient organiser = await SignedInAsync(Organiser);
        Guid pool = (await JsonAsync(await organiser.PostAsJsonAsync("api/v1/organiser/assets", body, Ct), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using StringContent csv = new($"kind,name,latitude,longitude,source_ref\npool,Lakeside Pool {suffix},{Deg(lat + 0.0001)},{Deg(lon)},pool-{suffix}\n", Encoding.UTF8, "text/csv");
        JsonElement imported = await JsonAsync(await organiser.PostAsync(Relative("api/v1/organiser/assets/import"), csv, Ct));
        imported.GetProperty("added").GetInt32().ShouldBe(1);

        JsonElement twins = await JsonAsync(await organiser.GetAsync(Relative($"api/v1/organiser/assets/{pool}/duplicates"), Ct));
        Guid twin = twins.EnumerateArray().Single().GetProperty("id").GetGuid();

        // Only the verified one is public, by neighbourhood code; the twin, merged, isn't.
        string listed = $"api/v1/public/assets?neighbourhood={Uri.EscapeDataString(code)}";
        using HttpClient anyone = api.Client();
        (await JsonAsync(await anyone.GetAsync(Relative(listed), Ct))).EnumerateArray().ShouldNotContain(a => a.GetProperty("id").GetGuid() == pool);
        (await organiser.PostAsync(Relative($"api/v1/organiser/assets/{pool}/verify"), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await organiser.PostAsJsonAsync($"api/v1/organiser/assets/{twin}/merge", new { into = pool }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        JsonElement shown = (await JsonAsync(await anyone.GetAsync(Relative(listed), Ct))).EnumerateArray().Single(a => a.GetProperty("id").GetGuid() == pool);
        shown.GetProperty("neighbourhood").GetString().ShouldBe(code);
        shown.GetProperty("kind").GetString().ShouldBe("pool");
        (await JsonAsync(await anyone.GetAsync(Relative(listed), Ct))).EnumerateArray().ShouldNotContain(a => a.GetProperty("id").GetGuid() == twin);
        (await JsonAsync(await organiser.GetAsync(Relative($"api/v1/organiser/assets/{twin}"), Ct))).GetProperty("mergedInto").GetGuid().ShouldBe(pool);

        await ProblemAsync(await anyone.GetAsync(Relative("api/v1/public/assets?kind=castle"), Ct), HttpStatusCode.BadRequest, "assets.kind");
        await ProblemAsync(await anyone.GetAsync(Relative("api/v1/public/assets?neighbourhood=nowhere"), Ct), HttpStatusCode.BadRequest, "assets.neighbourhood");
    }
}

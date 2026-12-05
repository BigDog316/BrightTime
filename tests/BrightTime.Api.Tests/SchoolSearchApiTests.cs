using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// <c>nearSchool</c> on <c>/api/v1/public/listings</c> and <c>/public/schools</c> (D184): a school is
/// the county's own reference data, so its place is the search's origin with nothing geocoded.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class SchoolSearchApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private async Task<(HttpResponseMessage Response, JsonElement Body)> GetAsync(string path)
    {
        using HttpClient client = api.Client();
        HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        JsonElement body = response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.Ordinal) == true
            ? await response.Content.ReadFromJsonAsync<JsonElement>(Ct)
            : default;
        return (response, body);
    }

    /// <summary>A school of the test's own, at a searchable listing's place unless told it has none.</summary>
    private async Task<(Guid Id, string Name)> SchoolAsync(bool active = true, bool placed = true)
    {
        Guid id = Guid.CreateVersion7();
        // The whole id: a version 7 id's first 12 hex digits are its millisecond, shared by schools made together.
        string name = "School Search " + id.ToString("N");
        await api.ExecuteAsync(
            """
            insert into platform.school (id, tenant_id, name, is_active, location)
            select @id, @t, @name, @active,
                   case when @placed then (select location from opportunity.listing_search where location is not null order by listing_id limit 1) end
            """, ("id", id), ("t", api.Data.TenantId), ("name", name), ("active", active), ("placed", placed));
        return (id, name);
    }

    [Fact]
    public async Task Schools_lists_the_active_schools_with_a_place()
    {
        RequireDatabase();
        (Guid placed, string placedName) = await SchoolAsync();
        (Guid closed, _) = await SchoolAsync(active: false);
        (Guid nowhere, _) = await SchoolAsync(placed: false);

        (HttpResponseMessage response, JsonElement body) = await GetAsync("api/v1/public/schools");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonElement[] schools = [.. body.EnumerateArray()];
        Guid[] ids = [.. schools.Select(s => s.GetProperty("id").GetGuid())];
        ids.ShouldContain(placed);
        ids.ShouldNotContain(closed);
        ids.ShouldNotContain(nowhere);
        JsonElement school = schools.Single(s => s.GetProperty("id").GetGuid() == placed);
        school.GetProperty("name").GetString().ShouldBe(placedName);
        school.GetProperty("location").GetProperty("latitude").GetDouble().ShouldBeInRange(-90, 90);
    }

    [Fact]
    public async Task A_school_narrows_the_search_to_its_radius_nearest_first()
    {
        RequireDatabase();
        (Guid school, _) = await SchoolAsync();

        (_, JsonElement everything) = await GetAsync("api/v1/public/listings?limit=100");
        (HttpResponseMessage response, JsonElement body) = await GetAsync(
            $"api/v1/public/listings?nearSchool={school}&radiusM=1500&sort=nearest&limit=100");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonElement[] items = [.. body.GetProperty("items").EnumerateArray()];
        items.ShouldNotBeEmpty();
        items.Length.ShouldBeLessThan(everything.GetProperty("items").GetArrayLength());
        double[] distances = [.. items.Select(i => i.GetProperty("distanceMetres").GetDouble())];
        distances.ShouldAllBe(d => d <= 1500);
        distances[0].ShouldBeLessThan(1, "the school stands at the first listing's place");
        distances.ShouldBe(distances.Order().ToArray(), "nearest first");
    }

    [Theory]
    [InlineData("nearSchool=not-an-id", "nearSchool")]
    [InlineData("nearSchool=0198f000-0000-7000-8000-000000000000", "nearSchool")]
    [InlineData("nearSchool={school}&nearNeighbourhood=hood-downtown", "nearSchool")]
    [InlineData("nearSchool={school}&nearAddress=1%20Main%20St", "nearAddress")]
    [InlineData("nearSchool={closed}", "nearSchool")]
    [InlineData("nearSchool={nowhere}", "nearSchool")]
    public async Task A_school_unknown_closed_without_a_place_or_with_another_place_is_refused(string query, string parameter)
    {
        ArgumentNullException.ThrowIfNull(query);
        RequireDatabase();
        (Guid school, _) = await SchoolAsync();
        (Guid closed, _) = await SchoolAsync(active: false);
        (Guid nowhere, _) = await SchoolAsync(placed: false);
        string path = "api/v1/public/listings?" + query
            .Replace("{school}", school.ToString(), StringComparison.Ordinal)
            .Replace("{closed}", closed.ToString(), StringComparison.Ordinal)
            .Replace("{nowhere}", nowhere.ToString(), StringComparison.Ordinal);

        (HttpResponseMessage response, JsonElement body) = await GetAsync(path);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        body.GetProperty("errors").TryGetProperty(parameter, out _).ShouldBeTrue(path);
    }

    [Fact]
    public async Task A_calendar_feed_takes_a_school_and_its_radius()
    {
        RequireDatabase();
        (Guid school, _) = await SchoolAsync();

        (HttpResponseMessage response, _) = await GetAsync(
            string.Create(CultureInfo.InvariantCulture, $"api/v1/public/listings.ics?nearSchool={school}&radiusM={2000}"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/calendar");
    }
}

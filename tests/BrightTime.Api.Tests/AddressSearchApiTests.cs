using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrightTime.Abstractions.Geocoding;

namespace BrightTime.Api.Tests;

/// <summary>
/// <c>nearAddress</c> and <c>radiusM</c> on <c>/api/v1/public/listings</c> (D183): the address is
/// geocoded in the request, inside the county, and only the point it gives is searched from.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class AddressSearchApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private async Task<(HttpResponseMessage Response, JsonElement Body)> GetAsync(string path)
    {
        using HttpClient client = api.Client();
        HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        JsonElement body = response.Content.Headers.ContentLength == 0 ? default : await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (response, body);
    }

    /// <summary>Where a searchable listing is held: a point the finder measures from.</summary>
    private async Task<(double Lat, double Lon)> AListingsPlaceAsync()
    {
        string point = await api.ScalarAsync<string>(
            """
            select st_y(location::geometry)::text || ' ' || st_x(location::geometry)::text
              from opportunity.listing_search where location is not null order by listing_id limit 1
            """);
        string[] parts = point.Split(' ');
        return (double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    private static string Address() => $"{System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, 999)} Test Street {Guid.NewGuid():N}"[..40];

    [Fact]
    public async Task An_address_found_in_the_county_narrows_the_search_to_its_radius_nearest_first()
    {
        RequireDatabase();
        (double lat, double lon) = await AListingsPlaceAsync();
        string address = Address();
        api.Geocoder.Answer(address, lat, lon);

        (HttpResponseMessage all, JsonElement everything) = await GetAsync("api/v1/public/listings?limit=100");
        (HttpResponseMessage response, JsonElement body) = await GetAsync(
            $"api/v1/public/listings?nearAddress={Uri.EscapeDataString(address)}&radiusM=1500&sort=nearest&limit=100");

        all.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonElement[] items = [.. body.GetProperty("items").EnumerateArray()];
        items.ShouldNotBeEmpty();
        items.Length.ShouldBeLessThan(everything.GetProperty("items").GetArrayLength());
        double[] distances = [.. items.Select(i => i.GetProperty("distanceMetres").GetDouble())];
        distances.ShouldAllBe(d => d <= 1500);
        distances[0].ShouldBeLessThan(1);
        distances.ShouldBe(distances.Order().ToArray(), "nearest first");

        // The county was the box searched in, and the listing's place is in it.
        api.Geocoder.LastWithin.ShouldNotBeNull().Contains(new SharedKernel.Geo.Coordinate(lat, lon)).ShouldBeTrue();
    }

    [Fact]
    public async Task An_address_not_found_or_found_only_as_a_town_is_a_validation_problem()
    {
        RequireDatabase();
        (double lat, double lon) = await AListingsPlaceAsync();
        string town = Address();
        api.Geocoder.Answer(town, lat, lon, GeocodeAccuracy.Locality);

        foreach (string address in new[] { Address(), town })
        {
            (HttpResponseMessage response, JsonElement body) = await GetAsync($"api/v1/public/listings?nearAddress={Uri.EscapeDataString(address)}");

            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            body.GetProperty("errors").TryGetProperty("nearAddress", out _).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task An_address_in_two_places_asks_which_and_the_one_chosen_is_searched_from()
    {
        RequireDatabase();
        (double lat, double lon) = await AListingsPlaceAsync();
        string address = Address();
        string tag = address[..6].Trim();
        string far = $"{tag} Main Street, Eastfield";
        string near = $"{tag} Main Street, Millbrook";
        api.Geocoder.AnswerPlaces(address, (far, lat + 0.05, lon), (near, lat, lon));
        string path = $"api/v1/public/listings?nearAddress={Uri.EscapeDataString(address)}&radiusM=1500&sort=nearest&limit=100";

        (HttpResponseMessage asked, JsonElement problem) = await GetAsync(path);

        asked.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        problem.GetProperty("errors").TryGetProperty("nearAddress", out _).ShouldBeTrue();
        problem.GetProperty("nearAddressChoices").EnumerateArray().Select(c => c.GetString()).ShouldBe([far, near]);

        (HttpResponseMessage chosen, JsonElement body) = await GetAsync(path + "&addressChoice=" + Uri.EscapeDataString(near.ToUpperInvariant()));

        chosen.StatusCode.ShouldBe(HttpStatusCode.OK);
        double[] distances = [.. body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("distanceMetres").GetDouble())];
        distances.ShouldNotBeEmpty();
        distances[0].ShouldBeLessThan(1, "searched from the place chosen, not the first match");

        // A choice that matches none of the places asks again.
        (HttpResponseMessage stale, JsonElement again) = await GetAsync(path + "&addressChoice=" + Uri.EscapeDataString("1 Elsewhere Road"));
        stale.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        again.GetProperty("nearAddressChoices").GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task Matches_less_than_a_kilometre_apart_are_one_place_and_the_best_is_taken()
    {
        RequireDatabase();
        (double lat, double lon) = await AListingsPlaceAsync();
        string address = Address();
        api.Geocoder.AnswerPlaces(address, ("Its building", lat, lon), ("Its street", lat + 0.005, lon));

        (HttpResponseMessage response, JsonElement body) = await GetAsync(
            $"api/v1/public/listings?nearAddress={Uri.EscapeDataString(address)}&radiusM=1500&sort=nearest&limit=100");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        body.GetProperty("items")[0].GetProperty("distanceMetres").GetDouble().ShouldBeLessThan(1);
    }

    [Theory]
    [InlineData("nearAddress=1%20Main%20St&nearNeighbourhood=hood-downtown", "nearAddress")]
    [InlineData("addressChoice=1%20Main%20Street%2C%20Millbrook", "addressChoice")]
    [InlineData("radiusM=2000", "radiusM")]
    [InlineData("nearAddress=1%20Main%20St&radiusM=50", "radiusM")]
    [InlineData("nearAddress=1%20Main%20St&radiusM=far", "radiusM")]
    public async Task An_address_with_a_neighbourhood_or_a_radius_without_one_is_refused(string query, string parameter)
    {
        RequireDatabase();
        (HttpResponseMessage response, JsonElement body) = await GetAsync("api/v1/public/listings?" + query);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        body.GetProperty("errors").TryGetProperty(parameter, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task A_geocoder_that_cant_answer_leaves_the_search_unfiltered_and_says_so()
    {
        RequireDatabase();
        api.Geocoder.Down = true;
        try
        {
            (HttpResponseMessage response, JsonElement body) = await GetAsync("api/v1/public/listings?nearAddress=1%20Main%20St&radiusM=1000&limit=100");
            (_, JsonElement plain) = await GetAsync("api/v1/public/listings?limit=100");

            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            body.GetProperty("items").GetArrayLength().ShouldBe(plain.GetProperty("items").GetArrayLength());
            body.GetProperty("notices").EnumerateArray().Select(n => n.GetProperty("key").GetString())
                .ShouldContain("finder.notice.address_unavailable");
        }
        finally
        {
            api.Geocoder.Down = false;
        }
    }

    [Fact]
    public async Task A_calendar_feed_refuses_an_address()
    {
        RequireDatabase();
        (HttpResponseMessage response, JsonElement body) = await GetAsync("api/v1/public/listings.ics?nearAddress=1%20Main%20St");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        body.GetProperty("errors").TryGetProperty("nearAddress", out _).ShouldBeTrue();
    }
}

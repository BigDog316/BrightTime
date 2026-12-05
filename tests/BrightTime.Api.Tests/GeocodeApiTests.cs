using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// <c>GET /api/v1/geocode?q=</c> (D192): the county's addresses matching what's been typed, as
/// labels only, never kept by anything between; nothing asked for a few characters; a geocoder
/// that can't answer says so without failing.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class GeocodeApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private async Task<(HttpResponseMessage Response, JsonElement Body)> SuggestAsync(string typed)
    {
        using HttpClient client = api.Client();
        HttpResponseMessage response = await client.GetAsync(new Uri("api/v1/geocode?q=" + Uri.EscapeDataString(typed), UriKind.Relative), Ct);
        return (response, await response.Content.ReadFromJsonAsync<JsonElement>(Ct));
    }

    private static string[] Suggestions(JsonElement body) => [.. body.GetProperty("suggestions").EnumerateArray().Select(s => s.GetString()!)];

    [Fact]
    public async Task The_countys_matches_come_back_as_labels_best_first_and_nothing_may_keep_them()
    {
        RequireDatabase();
        string typed = $"{Guid.NewGuid():N}"[..12] + " Main";
        api.Geocoder.AnswerPlaces(typed, ("12 Main Street, Millbrook", 42.0, -73.9), ("12 Main Street, Eastfield", 42.1, -73.8));

        (HttpResponseMessage response, JsonElement body) = await SuggestAsync(typed);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        body.GetProperty("available").GetBoolean().ShouldBeTrue();
        Suggestions(body).ShouldBe(["12 Main Street, Millbrook", "12 Main Street, Eastfield"]);
        body.ToString().ShouldNotContain("42.", customMessage: "labels only: no point leaves the server");
        api.Geocoder.LastWithin.ShouldNotBeNull("asked inside the county");

        (_, JsonElement nothing) = await SuggestAsync(typed + " Nowhere");
        Suggestions(nothing).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_few_characters_ask_nothing_and_a_geocoder_that_cant_answer_says_so()
    {
        RequireDatabase();
        api.Geocoder.Down = true;
        try
        {
            // Under six characters the geocoder isn't asked, so its being down doesn't show.
            (HttpResponseMessage few, JsonElement short_) = await SuggestAsync("12 Ma");
            few.StatusCode.ShouldBe(HttpStatusCode.OK);
            short_.GetProperty("available").GetBoolean().ShouldBeTrue();
            Suggestions(short_).ShouldBeEmpty();

            (HttpResponseMessage down, JsonElement body) = await SuggestAsync("12 Main Street");
            down.StatusCode.ShouldBe(HttpStatusCode.OK);
            body.GetProperty("available").GetBoolean().ShouldBeFalse();
            Suggestions(body).ShouldBeEmpty();
        }
        finally
        {
            api.Geocoder.Down = false;
        }
    }
}

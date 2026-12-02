using System.Net;

namespace BrightTime.Api.Tests;

/// <summary>
/// The API's headers (D153), on every response, a problem included: nothing in it may run, load
/// or be framed, it's never sniffed, and it sends no Referer.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class SecurityHeadersApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("api/v1/public/listings", HttpStatusCode.OK)]
    [InlineData("api/v1/public/listings.ics", HttpStatusCode.OK)]
    [InlineData("api/v1/public/listings/no-such-listing", HttpStatusCode.NotFound)]
    public async Task Every_response_is_locked_down(string path, HttpStatusCode status)
    {
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");
        using HttpClient client = api.Client();
        HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        response.StatusCode.ShouldBe(status);
        response.Headers.GetValues("Content-Security-Policy").Single().ShouldBe("default-src 'none'; frame-ancestors 'none'");
        response.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        response.Headers.GetValues("Referrer-Policy").Single().ShouldBe("no-referrer");
        response.Headers.GetValues("Permissions-Policy").Single().ShouldBe("camera=(), microphone=(), geolocation=(), payment=(), usb=()");
        response.Headers.Contains("Cross-Origin-Opener-Policy").ShouldBeFalse();
    }
}

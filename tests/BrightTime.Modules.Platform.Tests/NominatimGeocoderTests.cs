using System.Collections.Concurrent;
using System.Net;
using System.Text;
using BrightTime.Abstractions.Geocoding;
using BrightTime.Modules.Platform.Geocoding;
using BrightTime.SharedKernel.Geo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BrightTime.Modules.Platform.Tests;

/// <summary>The county's own geocoder (Q7, D183), against a stand-in for Nominatim.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Reliability", "CA2000:Dispose objects before losing scope",
    Justification = "Stand-in handlers and their clients hold no resources; each test's are dropped with it.")]
public sealed class NominatimGeocoderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly GeoBox County = new(-73.95, 41.05, -73.55, 41.35);

    private const string Address = "14 Quarry Hill Road, Fenwick Hollow";

    [Fact]
    public void The_request_asks_for_five_matches_with_their_addresses_inside_the_county_with_the_address_escaped()
    {
        string path = NominatimGeocoder.PathFor("  14 Quarry Hill Rd & Co #2 ", County);

        path.ShouldStartWith("search?");
        path.ShouldContain("format=jsonv2");
        path.ShouldContain("limit=5");
        path.ShouldContain("addressdetails=1");
        path.ShouldContain("countrycodes=us");
        path.ShouldContain("q=14%20Quarry%20Hill%20Rd%20%26%20Co%20%232&");
        path.ShouldContain("bounded=1");
        path.ShouldEndWith("viewbox=-73.95,41.35,-73.55,41.05", Case.Sensitive, "west, north, east, south");

        NominatimGeocoder.PathFor("1 Main St", null).ShouldNotContain("viewbox");
        NominatimGeocoder.PathFor(new string('x', 500), null).Length.ShouldBeLessThan(400);
    }

    [Theory]
    [InlineData(30, "building", "yes", "way", GeocodeAccuracy.Rooftop)]
    [InlineData(30, "place", "house", "node", GeocodeAccuracy.Parcel)]
    [InlineData(30, "place", "house", "way", GeocodeAccuracy.Interpolated)]
    [InlineData(30, "amenity", "school", "node", GeocodeAccuracy.Parcel)]
    [InlineData(26, "highway", "residential", "way", GeocodeAccuracy.Street)]
    [InlineData(27, "highway", "primary", "way", GeocodeAccuracy.Street)]
    [InlineData(21, "place", "postcode", "node", GeocodeAccuracy.Locality)]
    [InlineData(16, "boundary", "administrative", "relation", GeocodeAccuracy.Locality)]
    public void Accuracy_follows_what_Nominatim_matched(int rank, string category, string type, string osmType, GeocodeAccuracy expected) =>
        NominatimGeocoder.AccuracyOf(rank, category, type, osmType).ShouldBe(expected);

    [Fact]
    public async Task The_best_match_comes_back_as_a_point_with_its_accuracy_and_label()
    {
        Stub stub = new(HttpStatusCode.OK,
            """[{"lat":"41.2001","lon":"-73.7002","place_rank":30,"category":"building","type":"yes","osm_type":"way","display_name":"14, Quarry Hill Road, Fenwick Hollow, Kettle County, New York, 10599, United States","name":"","address":{"house_number":"14","road":"Quarry Hill Road","hamlet":"Fenwick Hollow","town":"Kettle","county":"Kettle County","state":"New York","postcode":"10599"}}]""");
        NominatimGeocoder geocoder = new(stub.Client());

        GeocodeResult found = (await geocoder.GeocodeTransientAsync(Address, County, Ct)).ShouldHaveSingleItem();

        found.Coordinate.ShouldBe(new Coordinate(41.2001, -73.7002));
        found.Accuracy.ShouldBe(GeocodeAccuracy.Rooftop);
        found.IsUsableForDistance.ShouldBeTrue();
        found.Label.ShouldBe("14 Quarry Hill Road, Fenwick Hollow");
        stub.Requests.ShouldHaveSingleItem().ShouldContain("q=14%20Quarry%20Hill%20Road");
    }

    [Fact]
    public async Task Every_match_inside_the_county_comes_back_best_first_and_one_outside_it_is_left_out()
    {
        NominatimGeocoder geocoder = new(new Stub(HttpStatusCode.OK,
            """
            [{"lat":"41.10","lon":"-73.90","place_rank":30,"category":"place","type":"house","osm_type":"node","address":{"house_number":"12","road":"Main Street","village":"Millbrook"}},
             {"lat":"40.70","lon":"-74.00","place_rank":30,"category":"place","type":"house","osm_type":"node","address":{"house_number":"12","road":"Main Street","city":"New York"}},
             {"lat":"41.30","lon":"-73.60","place_rank":26,"category":"highway","type":"residential","osm_type":"way","address":{"road":"Main Street","town":"Eastfield"}}]
            """).Client());

        IReadOnlyList<GeocodeResult> found = await geocoder.GeocodeCacheableAsync("12 Main St", County, Ct);

        found.Select(f => f.Label).ShouldBe(["12 Main Street, Millbrook", "Main Street, Eastfield"]);
        found[1].Accuracy.ShouldBe(GeocodeAccuracy.Street);
    }

    [Theory]
    [InlineData(null, "Quarry Hill Road", "14", "Fenwick Hollow", "14 Quarry Hill Road, Fenwick Hollow")]
    [InlineData("Kettle Library", null, null, "Millbrook", "Kettle Library, Millbrook")]
    [InlineData("", "Main Street", null, null, "Main Street")]
    [InlineData("", null, null, null, null)]
    public void A_label_is_the_street_or_the_name_then_the_town(string? name, string? road, string? number, string? village, string? expected)
    {
        Dictionary<string, string> address = new(StringComparer.Ordinal);
        foreach ((string key, string? value) in new[] { ("road", road), ("house_number", number), ("village", village) })
        {
            if (value is not null)
            {
                address[key] = value;
            }
        }

        NominatimGeocoder.LabelOf(name, address).ShouldBe(expected);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"lat":"40.7","lon":"-74.0","place_rank":30,"category":"building","type":"yes","osm_type":"way"}]""")]
    [InlineData("""[{"lat":"north","lon":"-73.7","place_rank":30}]""")]
    public async Task Nothing_found_or_found_outside_the_county_is_nothing(string body)
    {
        NominatimGeocoder geocoder = new(new Stub(HttpStatusCode.OK, body).Client());

        (await geocoder.GeocodeCacheableAsync(Address, County, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_town_is_found_but_not_close_enough_for_distance()
    {
        NominatimGeocoder geocoder = new(new Stub(HttpStatusCode.OK,
            """[{"lat":"41.2","lon":"-73.7","place_rank":16,"category":"boundary","type":"administrative","osm_type":"relation"}]""").Client());

        GeocodeResult found = (await geocoder.GeocodeTransientAsync("Fenwick Hollow", County, Ct)).ShouldHaveSingleItem();

        found.IsUsableForDistance.ShouldBeFalse();
    }

    [Fact]
    public async Task An_error_an_unreachable_server_or_a_slow_one_is_unavailable_and_never_says_the_address()
    {
        foreach (HttpClient client in new[]
        {
            new Stub(HttpStatusCode.InternalServerError, "{}").Client(),
            new Stub(HttpStatusCode.OK, "<html>not json</html>").Client(),
            new HttpClient(new Throwing(new HttpRequestException("Connection refused (nominatim:8080)"))) { BaseAddress = new Uri("http://nominatim:8080/") },
            new HttpClient(new Stub(HttpStatusCode.OK, "[]", TimeSpan.FromSeconds(5))) { BaseAddress = new Uri("http://nominatim:8080/"), Timeout = TimeSpan.FromMilliseconds(50) },
        })
        {
            using (client)
            {
                GeocoderUnavailableException failed = await Should.ThrowAsync<GeocoderUnavailableException>(
                    () => new NominatimGeocoder(client).GeocodeTransientAsync(Address, County, Ct));
                failed.Message.ShouldNotContain("Quarry");
                failed.InnerException.ShouldBeNull();
            }
        }
    }

    [Fact]
    public void Without_a_base_address_there_is_no_geocoder_and_a_bad_one_stops_the_host()
    {
        ServiceCollection none = new();
        none.AddGeocoding(new ConfigurationBuilder().Build());
        using (ServiceProvider provider = none.BuildServiceProvider())
        {
            IGeocoder geocoder = provider.GetRequiredService<IGeocoder>();
            geocoder.IsConfigured.ShouldBeFalse();
            Should.Throw<GeocoderUnavailableException>(() => geocoder.GeocodeTransientAsync(Address, null, Ct));
        }

        Should.Throw<InvalidOperationException>(() => new ServiceCollection().AddGeocoding(Settings("ftp://nominatim/")));
    }

    [Fact]
    public async Task The_configured_client_writes_no_log_line_with_the_address_in_it()
    {
        Stub stub = new(HttpStatusCode.OK, "[]");
        Captured logs = new();
        ServiceCollection services = new();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddGeocoding(Settings("http://nominatim:8080"));
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => stub));
        await using ServiceProvider provider = services.BuildServiceProvider();

        IGeocoder geocoder = provider.GetRequiredService<IGeocoder>();
        geocoder.ShouldBeOfType<NominatimGeocoder>();
        (await geocoder.GeocodeTransientAsync(Address, County, Ct)).ShouldBeEmpty();

        stub.Requests.ShouldHaveSingleItem().ShouldStartWith("http://nominatim:8080/search?");
        logs.Lines.ShouldNotContain(line => line.Contains("Quarry", StringComparison.OrdinalIgnoreCase) || line.Contains("search?", StringComparison.Ordinal));
    }

    private static IConfiguration Settings(string baseUrl) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [GeocodingServices.Section + ":BaseUrl"] = baseUrl }).Build();

    private sealed class Stub(HttpStatusCode status, string body, TimeSpan delay = default) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();

        public HttpClient Client() => new(this) { BaseAddress = new Uri("http://nominatim:8080/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!.AbsoluteUri);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Throwing(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }

    private sealed class Captured : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Writer(categoryName, Lines);

        public void Dispose()
        {
        }

        private sealed class Writer(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue(category + ": " + formatter(state, exception));
        }
    }
}

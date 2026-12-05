using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using BrightTime.Abstractions.Messaging;
using BrightTime.Seed;
using BrightTime.Seed.Kettle;
using BrightTime.SharedKernel.Time;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.Web.Tests;

/// <summary>
/// A seeded database of its own and the web app over it in SQL mode, with development
/// sign-in. Needs <c>BRIGHTTIME_TEST_CONNECTION</c> (a superuser); without it the tests skip.
/// </summary>
/// <remarks>
/// The logins mirror production's split: the web login is a member of brighttime_app and
/// brighttime_finder, and sign-in reads accounts as brighttime_auth. Roles are cluster-wide,
/// so they are created if absent and never altered otherwise.
/// <para>
/// Every console, password, passkey and external sign-in test shares this one database, and
/// several change the account they use (a password, a lockout, a suspension). So each test
/// uses a seeded organisation's account that no other test uses; check before reusing one.
/// </para>
/// </remarks>
public sealed partial class ConsoleFixture : IAsyncLifetime
{
    public const string DatabaseName = "brighttime_consoletest";
    private const string Password = "bt-test-only";

    private WebApplicationFactory<Program>? _root;
    private WebApplicationFactory<Program>? _factory;

    /// <summary>The configured site address. Reset links must use it whatever Host a request claims.</summary>
    public const string PublicBaseUrl = "https://kettle.localhost/";

    /// <summary>The tenant's primary domain, which every test request addresses, as a browser would.</summary>
    public const string Host = "kettle.localhost";

    /// <summary>Client options for the seeded tenant's host. Requests to any other host get a 404.</summary>
    public static WebApplicationFactoryClientOptions ClientOptions(bool cookies = true) => new()
    {
        AllowAutoRedirect = false,
        HandleCookies = cookies,
        BaseAddress = new Uri("http://" + Host),
    };

    /// <summary>The external identity provider the app is configured with.</summary>
    public FakeOidcProvider Idp { get; } = new();

    /// <summary>A school's provider (D162), offered only while the county's school sign-in is on.</summary>
    public FakeOidcProvider SchoolIdp { get; } = new(SchoolIssuer);

    public const string SchoolKey = "testschool";
    public const string SchoolIssuer = "https://school.example.test";
    public const string SchoolName = "Test School Portal";

    /// <summary>Every email the app sends, instead of sending it.</summary>
    public CapturedMail Mail { get; } = new();

    /// <summary>The finder's geocoder (D183): it finds only what a test tells it to.</summary>
    public BrightTime.TestDoubles.FakeGeocoder Geocoder { get; } = new();

    /// <summary>The site's texts (D188): kept to be read back, never sent.</summary>
    public BrightTime.TestDoubles.FakeSmsSender Texts { get; } = new();

    public string? SuperuserConnection { get; } = Environment.GetEnvironmentVariable("BRIGHTTIME_TEST_CONNECTION");

    /// <summary>The test deployment's client-hash key (base64), so a test can recompute a hash.</summary>
    public const string AuditHashKey = "YnJpZ2h0dGltZS10ZXN0LW9ubHktYXVkaXQtaGFzaC1rZXkhIQ==";

    public bool IsAvailable => SuperuserConnection is not null;

    /// <summary>The web host's own login, for tests that write as the application does.</summary>
    public string WebLoginConnection =>
        new NpgsqlConnectionStringBuilder(Connection) { Username = "bt_web_login", Password = Password }.ConnectionString;

    public string Connection => new NpgsqlConnectionStringBuilder(SuperuserConnection) { Database = DatabaseName }.ConnectionString;

    internal SeedData Data { get; private set; } = default!;

    public WebApplicationFactory<Program> Factory => _factory ?? throw new InvalidOperationException("No database.");

    public async ValueTask InitializeAsync()
    {
        if (SuperuserConnection is null)
        {
            return;
        }

        CancellationToken ct = TestContext.Current.CancellationToken;
        await EnsureLoginsAsync(ct);

        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(KettleListings.Zone);
        Data = await SeedDatabase.RecreateAsync(
            Connection, SeedDatabase.FindSchemaDirectory(AppContext.BaseDirectory),
            SystemClock.Instance.TodayIn(zone), null, ct);

        string As(string login) =>
            new NpgsqlConnectionStringBuilder(Connection) { Username = login, Password = Password }.ConnectionString;

        _root = new WebApplicationFactory<Program>();
        _factory = _root.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("Finder:Mode", "Sql");
            b.UseSetting("Tenancy:Mode", "Host");
            b.UseSetting("Audit:ClientHashKey", AuditHashKey);
            b.UseSetting("Tenancy:PublicScheme", "https");
            b.UseSetting("Finder:ConnectionString", As("bt_web_login"));
            b.UseSetting("Auth:ConnectionString", As("bt_auth_login"));
            b.UseSetting("Auth:DevelopmentSignIn", "true");
            b.UseSetting("Auth:SignInAttemptsPerMinute", "1000");
            b.UseSetting($"Auth:External:{FakeOidcProvider.Key}:DisplayName", FakeOidcProvider.DisplayName);
            b.UseSetting($"Auth:External:{FakeOidcProvider.Key}:Authority", FakeOidcProvider.Issuer);
            b.UseSetting($"Auth:External:{FakeOidcProvider.Key}:ClientId", FakeOidcProvider.ClientId);
            b.UseSetting($"Auth:External:{FakeOidcProvider.Key}:ClientSecret", "test-only-secret");
            b.UseSetting($"Auth:External:{SchoolKey}:DisplayName", SchoolName);
            b.UseSetting($"Auth:External:{SchoolKey}:Authority", SchoolIssuer);
            b.UseSetting($"Auth:External:{SchoolKey}:ClientId", FakeOidcProvider.ClientId);
            b.UseSetting($"Auth:External:{SchoolKey}:ClientSecret", "test-only-secret");
            b.UseSetting($"Auth:External:{SchoolKey}:School", "true");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IEmailSender>(Mail);
                s.AddSingleton<BrightTime.Abstractions.Geocoding.IGeocoder>(Geocoder);
                s.AddSingleton<BrightTime.Modules.Notifications.Texts.ISmsSender>(Texts);

                // The fake provider stands in for discovery and the back channel; everything
                // else about the handler is as configured for production.
                s.PostConfigure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
                    Auth.ExternalSignIn.SchemeFor(FakeOidcProvider.Key), o =>
                    {
                        o.Configuration = Idp.Configuration;
                        o.ConfigurationManager = new Microsoft.IdentityModel.Protocols.StaticConfigurationManager<Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration>(Idp.Configuration);
                        o.Backchannel = new HttpClient(Idp, disposeHandler: false);
                    });
                s.PostConfigure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
                    Auth.ExternalSignIn.SchemeFor(SchoolKey), o =>
                    {
                        o.Configuration = SchoolIdp.Configuration;
                        o.ConfigurationManager = new Microsoft.IdentityModel.Protocols.StaticConfigurationManager<Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration>(SchoolIdp.Configuration);
                        o.Backchannel = new HttpClient(SchoolIdp, disposeHandler: false);
                    });
            });
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_root is not null)
        {
            await _root.DisposeAsync();
        }

        Idp.Dispose();
        SchoolIdp.Dispose();
    }

    public Browser NewBrowser() => new(Factory.CreateClient(ClientOptions()));

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test assertions written as literals; values are bound parameters.")]
    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        await using NpgsqlConnection connection = new(Connection);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    private async Task EnsureLoginsAsync(CancellationToken ct)
    {
        await using NpgsqlConnection connection = new(SuperuserConnection);
        await connection.OpenAsync(ct);
        await using NpgsqlCommand command = new(
            $$"""
            do $$
            begin
              if not exists (select 1 from pg_roles where rolname = 'bt_web_login') then
                create role bt_web_login login password '{{Password}}';
              end if;
              if not exists (select 1 from pg_roles where rolname = 'bt_auth_login') then
                create role bt_auth_login login password '{{Password}}';
              end if;
              if not exists (select 1 from pg_roles where rolname = 'brighttime_app') then
                raise exception 'Apply db/schema once on this server first: the brighttime roles are missing.';
              end if;
            end $$;
            """, connection);
        await command.ExecuteNonQueryAsync(ct);

        // Grants after the schema exists, because the roles are created by 00-extensions-roles.sql.
        await using NpgsqlCommand grants = new(
            "grant brighttime_app, brighttime_finder to bt_web_login; grant brighttime_auth to bt_auth_login;", connection);
        await grants.ExecuteNonQueryAsync(ct);
    }
}

[CollectionDefinition(Name)]
public sealed class ConsoleDatabase : ICollectionFixture<ConsoleFixture>
{
    public const string Name = "console";
}

/// <summary>Captures outgoing email so a test can read the link a person would click.</summary>
public sealed class CapturedMail : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();

    public Task<DeliveryReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        _sent.Enqueue(message);
        return Task.FromResult(new DeliveryReceipt(true, Guid.NewGuid().ToString("N")));
    }

    public IReadOnlyList<EmailMessage> To(string address) =>
        [.. _sent.Where(m => string.Equals(m.To, address, StringComparison.OrdinalIgnoreCase))];

    /// <summary>The newest message to an address, waiting: mail is sent after the response.</summary>
    public async Task<EmailMessage?> WaitForAsync(string address, int alreadySeen = 0)
    {
        return await Eventually.SomethingAsync(() => To(address) is { } messages && messages.Count > alreadySeen ? messages[^1] : null,
            $"email number {alreadySeen + 1} to {address}");
    }
}

/// <summary>
/// A cookie-keeping client that speaks to the server-rendered forms: it reads the antiforgery
/// token from the page it is on and names the form it posts, as a browser does.
/// </summary>
public sealed partial class Browser(HttpClient client) : IDisposable
{
    public string Html { get; private set; } = string.Empty;

    public async Task<HttpResponseMessage> GetAsync(string path)
    {
        HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
        Html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return response;
    }

    /// <summary>Posts to a page's form. <paramref name="handler"/> is its <c>@formname</c>; null for a plain endpoint.</summary>
    public async Task<HttpResponseMessage> PostAsync(string path, string? handler, params (string Name, string Value)[] fields)
    {
        List<KeyValuePair<string, string>> body = [.. fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))];
        body.Add(new("__RequestVerificationToken", Token()));
        if (handler is not null)
        {
            body.Add(new("_handler", handler));
        }

        using var content = new FormUrlEncodedContent(body);
        HttpResponseMessage response = await client.PostAsync(new Uri(path, UriKind.Relative), content, TestContext.Current.CancellationToken);
        Html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return response;
    }

    /// <summary>Posts a form with a file, as a browser does for <c>enctype="multipart/form-data"</c>.</summary>
    public Task<HttpResponseMessage> PostFileAsync(string path, string handler, (string Name, string FileName, string Content) file, params (string Name, string Value)[] fields) =>
        PostFileAsync(path, handler, (file.Name, file.FileName, System.Text.Encoding.UTF8.GetBytes(file.Content), "text/csv"), fields);

    /// <summary>Posts a file of any type, as a form with <c>enctype="multipart/form-data"</c> does (D87's badge image).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Each part is owned, and disposed, by the multipart content it is added to.")]
    public async Task<HttpResponseMessage> PostFileAsync(string path, string handler, (string Name, string FileName, byte[] Bytes, string ContentType) file, params (string Name, string Value)[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        using var content = new MultipartFormDataContent();
        foreach ((string name, string value) in fields)
        {
            content.Add(new StringContent(value), name);
        }

        content.Add(new StringContent(Token()), "__RequestVerificationToken");
        content.Add(new StringContent(handler), "_handler");
        var bytes = new ByteArrayContent(file.Bytes);
        bytes.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(file.ContentType);
        content.Add(bytes, file.Name, file.FileName);

        HttpResponseMessage response = await client.PostAsync(new Uri(path, UriKind.Relative), content, TestContext.Current.CancellationToken);
        Html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return response;
    }

    /// <summary>Posts JSON as passkeys.js does: antiforgery token in a header, from the current page.</summary>
    public async Task<HttpResponseMessage> PostJsonAsync(string path, System.Text.Json.Nodes.JsonNode body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("RequestVerificationToken", Token());
        HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return response;
    }

    public async Task SignInAsync(string email)
    {
        await GetAsync("/dev/sign-in");
        HttpResponseMessage response = await PostAsync("/dev/sign-in/as", null, ("userId", SeedIds.For("user/" + email).ToString()));
        response.StatusCode.ShouldBe(HttpStatusCode.Redirect, $"signing in as {email}");
    }

    private string? _pageToken;

    /// <summary>The token on the page in view. A JSON response replaces the body, not the page, as in a browser.</summary>
    private string Token()
    {
        Match match = TokenPattern().Match(Html);
        if (match.Success)
        {
            _pageToken = WebUtility.HtmlDecode(match.Groups[1].Value);
        }

        _pageToken.ShouldNotBeNull("the current page has no antiforgery token");
        return _pageToken;
    }

    public void Dispose() => client.Dispose();

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();
}

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Playwright;
using Npgsql;

namespace BrightTime.E2E.Tests;

/// <summary>
/// A search widget (D150) on a partner's page, in a real browser. The partner's origin frames it,
/// and the frame fits the widget whether it grows or shrinks (D201): before that fix, a search that
/// found less left the frame at its tallest. An origin the widget doesn't list can't frame it.
/// </summary>
/// <remarks>
/// The partner's page is served by a small server of the test's own on loopback, not answered by
/// the browser (<c>RouteAsync</c>): Chromium counts a page it was handed as public, and its local
/// network access checks then refuse the frame before the site's policy is asked.
/// </remarks>
[Collection(Site.Name)]
public sealed class WidgetEmbedTests(SiteFixture site)
{
    private const string Label = "Free things to do";

    [Theory]
    [MemberData(nameof(Engines.All), MemberType = typeof(Engines))]
    public async Task A_partners_page_frames_the_widget_and_the_frame_fits_it_as_it_grows_and_shrinks(string engine)
    {
        Assert.SkipWhen(site.SkipReason is not null, site.SkipReason ?? string.Empty);
        await using PartnerSite partner = new();
        partner.Page = Snippet(await WidgetAsync(partner.Origin));

        await site.RunAsync(engine, async page =>
        {
            await page.GotoAsync(partner.Origin + "/");
            ILocator frame = page.Locator("iframe[data-brighttime-widget]");
            IFrameLocator widget = page.FrameLocator("iframe[data-brighttime-widget]");
            await Assertions.Expect(widget.Locator("h1")).ToHaveTextAsync(Label);
            await Assertions.Expect(widget.Locator("#embed-results")).ToBeVisibleAsync();

            // The seed's free listings are taller than the frame's first 600 pixels: it grows to fit them.
            double tall = await FittedAsync(frame);
            tall.ShouldBeGreaterThan(600);

            // A search inside the frame that finds nothing: the widget is short now, and so is the frame.
            IFrame inside = (await (await frame.ElementHandleAsync()).ContentFrameAsync())!;
            await widget.Locator("input[name=q]").FillAsync("zzqxv");
            await widget.Locator("button[type=submit]").ClickAsync();
            await inside.WaitForURLAsync(url => url.Contains("q=zzqxv", StringComparison.Ordinal));
            await Assertions.Expect(widget.Locator("h1")).ToHaveTextAsync(Label);
            double shorter = await FittedAsync(frame);
            shorter.ShouldBeLessThan(600, $"the frame shrank from {tall} px to fit a search that found nothing");
        });
    }

    [Theory]
    [MemberData(nameof(Engines.All), MemberType = typeof(Engines))]
    public async Task An_origin_the_widget_does_not_list_cannot_frame_it(string engine)
    {
        Assert.SkipWhen(site.SkipReason is not null, site.SkipReason ?? string.Empty);
        await using PartnerSite partner = new();
        await using PartnerSite stranger = new();
        stranger.Page = Snippet(await WidgetAsync(partner.Origin));

        // The browser's refusal is the point here, so the policy gate's refusals are this test's to read.
        IReadOnlyList<string> heard = [];
        await site.RunAsync(engine, async page =>
        {
            await page.GotoAsync(stranger.Origin + "/", new PageGotoOptions { WaitUntil = WaitUntilState.Load });
            IFrame inside = (await (await page.Locator("iframe[data-brighttime-widget]").ElementHandleAsync()).ContentFrameAsync())!;
            string shown;
            try
            {
                shown = await inside.EvaluateAsync<string>("() => document.body ? document.body.innerText : ''");
            }
            catch (PlaywrightException)
            {
                shown = string.Empty; // A refused frame can be a browser error page that can't be read.
            }

            shown.ShouldNotContain(Label);
        }, refusals: seen => heard = seen);

        heard.ShouldContain(m => m.Contains("frame-ancestors", StringComparison.Ordinal), "refused by the widget's own policy");
    }

    /// <summary>
    /// The frame's height once it fits the widget's body, to the pixel. Fails saying both heights if
    /// it doesn't within ten seconds.
    /// </summary>
    private static async Task<double> FittedAsync(ILocator frame)
    {
        IFrame inside = (await (await frame.ElementHandleAsync()).ContentFrameAsync())!;
        double outer = 0, inner = 0;
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(10); await Task.Delay(100))
        {
            try
            {
                outer = await frame.EvaluateAsync<double>("f => f.getBoundingClientRect().height");
                inner = await inside.EvaluateAsync<double>("() => document.body.getBoundingClientRect().height");
            }
            catch (PlaywrightException)
            {
                continue; // The frame is between pages.
            }

            if (Math.Abs(outer - Math.Ceiling(inner)) <= 1)
            {
                return outer;
            }
        }

        throw new ShouldAssertException($"Waited 10 s for the frame to fit its widget; the last read was a frame of {outer} px for a widget of {inner} px.");
    }

    /// <summary>A partner's page with the snippet the console gives for the widget.</summary>
    private string Snippet(string key) => $"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><title>Kettleton Library</title></head>
        <body><h1>Things to do</h1>
        <iframe src="{site.BaseUrl}embed/{key}" title="{Label}" loading="lazy" data-brighttime-widget style="width: 100%; border: 0" height="600"></iframe>
        <script src="{site.BaseUrl}embed.js" async></script>
        </body></html>
        """;

    /// <summary>A free-only search widget under a key of its own, listing only <paramref name="origin"/>.</summary>
    private async Task<string> WidgetAsync(string origin)
    {
        string key = "w" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        string clientId = "bt" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        await using NpgsqlConnection connection = new(site.Connection);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using NpgsqlCommand command = new(
            """
            with t as (select id from platform.tenant where slug = 'kettle'),
            c as (
              insert into platform.api_client (id, tenant_id, name, client_id, secret_hash, scopes, allowed_origins)
              select gen_random_uuid(), t.id, 'Kettleton Library ' || @client, @client, '\x00', array['listings.read'], array[@origin] from t
              returning id, tenant_id)
            insert into integration.widget_config (id, tenant_id, api_client_id, widget_key, label, widget_kind, preset_filters, allowed_origins)
            select gen_random_uuid(), c.tenant_id, c.id, @key, @label, 'search', '{"freeOnly": true}', array[@origin] from c
            """, connection);
        command.Parameters.AddWithValue("client", clientId);
        command.Parameters.AddWithValue("origin", origin);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("label", Label);
        (await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        return key;
    }

    /// <summary>
    /// A partner's website on a loopback port: <c>/</c> is <see cref="Page"/>, anything else a 404.
    /// Just enough HTTP/1.1 for a browser: each connection takes one request and is closed.
    /// </summary>
    private sealed class PartnerSite : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;

        public PartnerSite()
        {
            _listener.Start();
            Origin = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
            _serving = ServeAsync();
        }

        /// <summary>The site's origin, as a widget lists it.</summary>
        public string Origin { get; }

        /// <summary>The page at <c>/</c>.</summary>
        public string Page { get; set; } = string.Empty;

        private async Task ServeAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                _ = AnswerAsync(client);
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();
                    StringBuilder head = new();
                    byte[] buffer = new byte[4096];
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        int read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    bool root = head.ToString().StartsWith("GET / ", StringComparison.Ordinal);
                    byte[] body = Encoding.UTF8.GetBytes(root ? Page : "Not found");
                    byte[] status = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
                        $"HTTP/1.1 {(root ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/{(root ? "html" : "plain")}; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                    await stream.WriteAsync(status, _stop.Token);
                    await stream.WriteAsync(body, _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
                {
                    // The browser hung up, or the test is over.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Dispose();
            await _serving;
            _stop.Dispose();
        }
    }
}

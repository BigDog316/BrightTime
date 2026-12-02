using System.Net;
using BrightTime.Modules.Integrations.Traffic;
using BrightTime.Seed.Kettle;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Web.Tests;

/// <summary>
/// Widgets on the website (D150). The county's organiser makes a key, then a search widget under it
/// that shows free programs; the builder shows its preview and the snippet to paste. Anyone opens the
/// widget's page, which only the county's site and the widget's listed sites may frame, with links that
/// open on the county's site and none of the website's scripts; each view is counted against the key,
/// the builder's preview isn't. Every other page may be framed only by the county's site. Switched off,
/// the widget's page is gone; a provider's admin can't reach the builder.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class WidgetConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;
    private const string Site = "https://library.example.org";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    /// <summary>Who may frame the response: the page's policy has more in it (D153), which <c>SecurityHeadersWebTests</c> checks.</summary>
    private static string Csp(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Content-Security-Policy", out IEnumerable<string>? values)
            ? string.Join(";", values).Split(';', StringSplitOptions.TrimEntries).FirstOrDefault(d => d.StartsWith("frame-ancestors", StringComparison.Ordinal)) ?? ""
            : "";

    // Counted under the route, as API calls are, so a partner's widgets don't add a row each.
    private Task<long> ViewsAsync(Guid client) =>
        db.ScalarAsync<long>("select coalesce(sum(request_count), 0)::bigint from integration.api_request_metric where api_client_id = @c and endpoint = '/embed/{key}'",
            ("c", client));

    [Fact]
    public async Task An_organiser_makes_a_widget_anyone_sees_it_framed_only_by_its_sites_and_views_are_counted()
    {
        RequireDatabase();
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string label = "Free at the library " + suffix;
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);

        await organiser.GetAsync("/organiser/api-clients");
        (await organiser.PostAsync("/organiser/api-clients", "create",
            ("new-name", "Library widgets " + suffix), ("new-scope", "listings.read"), ("new-rate", "60"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Guid client = await db.ScalarAsync<Guid>("select id from platform.api_client where name = @n", ("n", "Library widgets " + suffix));

        (await organiser.GetAsync("/organiser/widgets")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("[widget.");
        organiser.Html.ShouldContain("href=\"/organiser/widgets\"");
        Csp(await organiser.GetAsync("/organiser/widgets")).ShouldBe("frame-ancestors 'self'");

        (await organiser.PostAsync("/organiser/widgets", "create",
            ("new-client", client.ToString()), ("new-label", label), ("new-kind", "search"), ("new-accent", "#ffcc00"), ("new-origins", Site))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(organiser.Html).ShouldContain("too light to read against white");

        await organiser.GetAsync("/organiser/widgets");
        HttpResponseMessage made = await organiser.PostAsync("/organiser/widgets", "create",
            ("new-client", client.ToString()), ("new-label", label), ("new-kind", "search"), ("new-free", "1"), ("new-listing-kind", "program"),
            ("new-accent", "#1f5fae"), ("new-origins", Site + "\nhttps://branch.example.org"));
        made.Headers.Location!.PathAndQuery.ShouldBe("/organiser/widgets?done=created");
        string key = await db.ScalarAsync<string>("select widget_key from integration.widget_config where label = @l", ("l", label));
        Guid id = await db.ScalarAsync<Guid>("select id from integration.widget_config where widget_key = @k", ("k", key));

        await organiser.GetAsync("/organiser/widgets?done=created");
        string page = Shown(organiser.Html);
        page.ShouldContain(label);
        page.ShouldContain($"src=\"/embed/{key}?preview=1\"");
        page.ShouldContain($"<iframe src=\"{ConsoleFixture.PublicBaseUrl}embed/{key}\" title=\"{label}\" data-brighttime-widget");
        page.ShouldContain($"<script src=\"{ConsoleFixture.PublicBaseUrl}embed.js\" async></script>");

        using Browser visitor = db.NewBrowser();
        HttpResponseMessage shown = await visitor.GetAsync($"/embed/{key}");
        shown.StatusCode.ShouldBe(HttpStatusCode.OK);
        Csp(shown).ShouldBe($"frame-ancestors 'self' {Site} https://branch.example.org");
        shown.Headers.Contains("X-Frame-Options").ShouldBeFalse();
        string embed = Shown(visitor.Html);
        embed.ShouldContain(label);
        embed.ShouldContain("<base href=\"/\" target=\"_blank\"");
        embed.ShouldContain("<script src=\"embed-frame.");
        embed.ShouldContain("--bt-accent: #1f5fae");
        embed.ShouldNotContain("blazor.web.js");
        embed.ShouldNotContain("[widget.");
        (await visitor.GetAsync($"/embed/{key}?preview=1")).StatusCode.ShouldBe(HttpStatusCode.OK);

        await db.Factory.Services.GetRequiredService<ApiTrafficFlusher>().FlushAsync(TestContext.Current.CancellationToken);
        (await ViewsAsync(client)).ShouldBe(1);

        Csp(await visitor.GetAsync("/search")).ShouldBe("frame-ancestors 'self'");
        (await visitor.GetAsync("/embed/w000000000000")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await organiser.GetAsync("/organiser/widgets");
        (await organiser.PostAsync("/organiser/widgets", "enable-" + id)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/widgets?done=disabled");
        (await visitor.GetAsync($"/embed/{key}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage denied = await provider.GetAsync("/organiser/widgets");
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/access-denied");
    }
}

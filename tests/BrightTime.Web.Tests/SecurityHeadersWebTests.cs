using System.Net;
using System.Text.RegularExpressions;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// The website's headers (D153). A page's policy lets it run and style only this site's files and
/// what carries the request's nonce (the import map), a fresh one each time; post only here and to
/// the external sign-in provider; open its own socket; and be framed only here. No page has a
/// script without a source or the nonce, or a style attribute. A file carries only who may frame
/// it, and a widget's page lets its sites frame it and sets its
/// accent with the nonce. Everything is never sniffed, refers only its origin cross-site, and opens
/// nothing that can reach back.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed partial class SecurityHeadersWebTests(ConsoleFixture db)
{
    private const string Site = "https://library.example.org";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    [GeneratedRegex("<script(?<attributes>[^>]*)>")]
    private static partial Regex Script();

    [GeneratedRegex("'nonce-(?<nonce>[0-9a-f]+)'")]
    private static partial Regex Nonce();

    private static string Policy(HttpResponseMessage response) => string.Join(";", response.Headers.GetValues("Content-Security-Policy"));

    private static string[] Directives(string policy) => policy.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static void HasTheStandardHeaders(HttpResponseMessage response)
    {
        response.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        response.Headers.GetValues("Referrer-Policy").Single().ShouldBe("strict-origin-when-cross-origin");
        response.Headers.GetValues("Permissions-Policy").Single().ShouldBe("camera=(), microphone=(), geolocation=(), payment=(), usb=()");
        response.Headers.GetValues("Cross-Origin-Opener-Policy").Single().ShouldBe("same-origin");
    }

    /// <summary>Every script on the page loads a file of this site's, is data, or carries the page's nonce.</summary>
    private static void OnlyNoncedInlineScripts(string html, string nonce)
    {
        MatchCollection scripts = Script().Matches(html);
        scripts.Count.ShouldBeGreaterThan(0);
        foreach (Match script in scripts)
        {
            string attributes = script.Groups["attributes"].Value;
            bool allowed = attributes.Contains("src=\"", StringComparison.Ordinal)
                || attributes.Contains("type=\"application/json\"", StringComparison.Ordinal)
                || attributes.Contains($"nonce=\"{nonce}\"", StringComparison.Ordinal);
            allowed.ShouldBeTrue($"<script{attributes}> has no source and not the page's nonce");
            attributes.ShouldNotContain("src=\"http", Case.Sensitive, "scripts load from this site");
        }

        html.ShouldNotContain(" style=\"");
    }

    [Fact]
    public async Task A_page_runs_only_this_sites_files_and_its_nonce_and_posts_only_here_and_to_the_sign_in_provider()
    {
        RequireDatabase();
        using Browser visitor = db.NewBrowser();
        HttpResponseMessage first = await visitor.GetAsync("/search?kind=program");
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        HasTheStandardHeaders(first);
        string policy = Policy(first);
        string nonce = Nonce().Match(policy).Groups["nonce"].Value;
        nonce.Length.ShouldBe(32, "16 random bytes, in hex");

        string[] directives = Directives(policy);
        directives.ShouldContain("default-src 'self'");
        directives.ShouldContain($"script-src 'self' 'nonce-{nonce}'");
        directives.ShouldContain($"style-src 'self' 'nonce-{nonce}'");
        directives.ShouldContain("img-src 'self' data:");
        directives.ShouldContain("object-src 'none'");
        directives.ShouldContain("base-uri 'self'");
        directives.ShouldContain($"form-action 'self' {FakeOidcProvider.Issuer} {ConsoleFixture.SchoolIssuer}", customMessage: "every configured provider, a school's too (D162)");
        directives.ShouldContain("frame-ancestors 'self'");
        directives.Single(d => d.StartsWith("connect-src", StringComparison.Ordinal)).ShouldMatch($@"connect-src 'self' wss?://{Regex.Escape(ConsoleFixture.Host)}( |$)");
        policy.ShouldNotContain("unsafe-inline");
        policy.ShouldNotContain("unsafe-eval");

        visitor.Html.ShouldContain($"<script type=\"importmap\" nonce=\"{nonce}\">");
        OnlyNoncedInlineScripts(visitor.Html, nonce);

        // A fresh nonce on every page.
        HttpResponseMessage second = await visitor.GetAsync("/");
        string again = Nonce().Match(Policy(second)).Groups["nonce"].Value;
        again.ShouldNotBe(nonce);
        OnlyNoncedInlineScripts(visitor.Html, again);

        // A console page too, signed in.
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(KettleAccounts.OrganiserEmail);
        HttpResponseMessage console = await organiser.GetAsync("/organiser/widgets");
        console.StatusCode.ShouldBe(HttpStatusCode.OK);
        HasTheStandardHeaders(console);
        OnlyNoncedInlineScripts(organiser.Html, Nonce().Match(Policy(console)).Groups["nonce"].Value);
    }

    [Fact]
    public async Task A_file_carries_only_who_may_frame_it()
    {
        RequireDatabase();
        using Browser visitor = db.NewBrowser();
        HttpResponseMessage feed = await visitor.GetAsync("/search/calendar.ics?kind=program");
        feed.StatusCode.ShouldBe(HttpStatusCode.OK);
        Policy(feed).ShouldBe("frame-ancestors 'self'");
        feed.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");

        // A picture keeps its own policy; MediaSizesTests checks it is still the sandbox.
        HttpResponseMessage template = await visitor.GetAsync(BrightTime.Web.Components.Console.Provider.ImportPage.TemplatePath);
        template.StatusCode.ShouldBe(HttpStatusCode.OK);
        Policy(template).ShouldBe("frame-ancestors 'self'");
    }

    [Fact]
    public async Task A_widgets_page_lets_its_sites_frame_it_and_sets_its_accent_with_the_nonce()
    {
        RequireDatabase();
        string suffix = Guid.NewGuid().ToString("N")[..8];
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(KettleAccounts.OrganiserEmail);
        await organiser.GetAsync("/organiser/api-clients");
        await organiser.PostAsync("/organiser/api-clients", "create", ("new-name", "Headers " + suffix), ("new-scope", "listings.read"), ("new-rate", "60"));
        Guid client = await db.ScalarAsync<Guid>("select id from platform.api_client where name = @n", ("n", "Headers " + suffix));
        await organiser.GetAsync("/organiser/widgets");
        await organiser.PostAsync("/organiser/widgets", "create",
            ("new-client", client.ToString()), ("new-label", "Framed " + suffix), ("new-kind", "search"), ("new-accent", "#1f5fae"), ("new-origins", Site));
        string key = await db.ScalarAsync<string>("select widget_key from integration.widget_config where label = @l", ("l", "Framed " + suffix));

        using Browser visitor = db.NewBrowser();
        HttpResponseMessage embed = await visitor.GetAsync($"/embed/{key}");
        embed.StatusCode.ShouldBe(HttpStatusCode.OK);
        embed.Headers.Contains("X-Frame-Options").ShouldBeFalse();
        string policy = Policy(embed);
        Directives(policy).ShouldContain($"frame-ancestors 'self' {Site}");
        string nonce = Nonce().Match(policy).Groups["nonce"].Value;
        visitor.Html.ShouldContain($"<style nonce=\"{nonce}\">.embed-widget {{ --bt-accent: #1f5fae; }}</style>");
        OnlyNoncedInlineScripts(visitor.Html, nonce);
    }
}

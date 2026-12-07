using System.Text.RegularExpressions;
using BrightTime.Seed.Kettle;
using Microsoft.Playwright;

namespace BrightTime.E2E.Tests;

/// <summary>
/// No page shows a bare browser control (D204). Every text box, select and text area the website
/// shows has the field rule's look: a rounded edge, and the height of a finger (2.75rem). Checked
/// in the browser, because only the browser knows which rule reached a control: a control outside
/// a <c>.field</c> or the editor rendered as the browser's own, beside styled ones. The public
/// pages are <see cref="PublicRoutes.All"/>; the consoles, a set of pages for an organisation's
/// admin and for the county's organiser.
/// </summary>
/// <remarks>Chromium only: this is about which CSS rule applies, which both engines agree on.</remarks>
[Collection(Site.Name)]
public sealed class ControlStyleTests(SiteFixture site)
{
    /// <summary>Each visible text box, select or text area in the page's main without the field rule's look.</summary>
    private const string BareControls = """
        () => [...document.querySelectorAll('main input, main select, main textarea')]
          .filter(e => !['hidden', 'checkbox', 'radio', 'submit', 'button', 'file', 'image', 'reset', 'range', 'color']
            .includes((e.getAttribute('type') || '').toLowerCase()))
          .filter(e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; })
          .filter(e => { const s = getComputedStyle(e); return parseFloat(s.borderTopLeftRadius) < 5 || parseFloat(s.minHeight) < 40; })
          .map(e => e.tagName.toLowerCase() + (e.type ? '[' + e.type + ']' : '') + (e.id ? '#' + e.id : e.name ? '[name=' + e.name + ']' : ''))
        """;

    public static TheoryData<string> Routes()
    {
        TheoryData<string> data = [];
        foreach (string route in PublicRoutes.All)
        {
            data.Add(route);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task A_public_page_shows_no_bare_browser_control(string route)
    {
        Assert.SkipWhen(site.SkipReason is not null, site.SkipReason ?? string.Empty);
        await site.RunAsync(Engines.Chromium, async page =>
        {
            await page.GoAsync(PublicRoutes.Resolve(site, route));
            (await page.EvaluateAsync<string[]>(BareControls)).ShouldBeEmpty(route);
        });
    }

    [Fact]
    public async Task An_organisations_console_shows_no_bare_browser_control()
    {
        Assert.SkipWhen(site.SkipReason is not null, site.SkipReason ?? string.Empty);
        var listing = PublicRoutes.PublishedListing(site);
        var org = PublicRoutes.Organisation(site, listing.OrgId);
        string home = $"/provider/orgs/{org.Id}";
        string[] pages =
        [
            home,
            $"{home}/listings/new",
            $"{home}/listings/{listing.Id}",
            $"{home}/listings/{listing.Id}/applications",
            $"{home}/listings/{listing.Id}/roster",
            $"{home}/staff",
            $"{home}/forms",
            $"{home}/messages",
            $"{home}/badges",
            $"{home}/reports",
            $"{home}/dashboard",
        ];

        await site.RunAsync(Engines.Chromium, page => CheckAsync(page, $"admin@{org.Slug}.example.org", pages));
    }

    [Fact]
    public async Task The_organisers_console_shows_no_bare_browser_control()
    {
        Assert.SkipWhen(site.SkipReason is not null, site.SkipReason ?? string.Empty);
        string[] pages =
        [
            "/organiser",
            "/organiser/review",
            "/organiser/audit",
            "/organiser/wording",
            "/organiser/incidents",
            "/organiser/widgets",
            "/organiser/collections",
            "/organiser/taxonomy",
            "/organiser/dashboard",
            "/organiser/supply",
        ];

        await site.RunAsync(Engines.Chromium, page => CheckAsync(page, KettleAccounts.OrganiserEmail, pages));
    }

    private static async Task CheckAsync(IPage page, string who, string[] pages)
    {
        await page.GoAsync("/dev/sign-in");
        await page.GetByRole(AriaRole.Button, new() { Name = who, Exact = true }).First.ClickAsync();
        await page.ArrivedAsync(new Regex("^(?!.*/dev/sign-in)"));

        List<string> bare = [];
        foreach (string path in pages)
        {
            await page.GoAsync(path);
            new Uri(page.Url).AbsolutePath.ShouldBe(path, $"{who} couldn't open {path}");
            bare.AddRange((await page.EvaluateAsync<string[]>(BareControls)).Select(c => $"{path}: {c}"));
        }

        bare.ShouldBeEmpty();
    }
}

using Microsoft.Playwright;

namespace BrightTime.E2E.Tests;

/// <summary>
/// The content security policy gate (D153). Every test's steps fail on anything the page's policy
/// refused (<see cref="SiteFixture.RunAsync"/>); this is the control: an inline script and a style
/// attribute planted on a page are refused, and the gate hears it, in both engines. The interactive
/// pages' live connection is allowed, so the console's pages, which <see cref="KeyboardTests"/>
/// drives, run.
/// </summary>
[Collection(Site.Name)]
public sealed class ContentSecurityTests(SiteFixture site)
{
    [Theory]
    [MemberData(nameof(Engines.All), MemberType = typeof(Engines))]
    public async Task A_planted_inline_script_and_style_are_refused_and_the_gate_hears_it(string engine)
    {
        Assert.SkipWhen(site.SkipReason is not null, site.SkipReason ?? string.Empty);

        IReadOnlyList<string> heard = [];
        await site.RunAsync(engine, async page =>
        {
            await page.GoAsync("/");
            await page.RunAndWaitForConsoleMessageAsync(
                () => page.EvaluateAsync("""
                    () => {
                        const s = document.createElement('script');
                        s.textContent = 'window.planted = true';
                        document.body.appendChild(s);
                    }
                    """),
                new PageRunAndWaitForConsoleMessageOptions { Predicate = m => m.Text.Contains("Content Security Policy", StringComparison.OrdinalIgnoreCase) });
            (await page.EvaluateAsync<bool>("() => window.planted === true")).ShouldBeFalse("the planted script didn't run");

            await page.RunAndWaitForConsoleMessageAsync(
                () => page.EvaluateAsync("() => document.querySelector('main').insertAdjacentHTML('beforeend', '<p style=\"color: rgb(255, 0, 0)\">planted</p>')"),
                new PageRunAndWaitForConsoleMessageOptions { Predicate = m => m.Text.Contains("Content Security Policy", StringComparison.OrdinalIgnoreCase) && m.Text.Contains("style", StringComparison.OrdinalIgnoreCase) });
            (await page.EvaluateAsync<string>("() => getComputedStyle(document.querySelector('main p:last-child')).color")).ShouldNotBe("rgb(255, 0, 0)");
        }, refusals: seen => heard = seen);

        heard.Count.ShouldBeGreaterThanOrEqualTo(2);
    }
}

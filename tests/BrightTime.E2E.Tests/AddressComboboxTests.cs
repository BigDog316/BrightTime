using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace BrightTime.E2E.Tests;

/// <summary>
/// The finder's address field as a combobox (D194), with its suggestions (D192), in a real
/// browser: the arrow keys move through the options without leaving the field, Enter takes one
/// instead of sending the form, Escape closes the list, and a click takes one too. The API isn't
/// running here, so the browser answers the suggestions itself.
/// </summary>
[Collection(Site.Name)]
public sealed partial class AddressComboboxTests(SiteFixture site)
{
    private const string Millbrook = "12 Main Street, Millbrook";
    private const string Falls = "12 Main Street, Kettle Falls";

    [Theory]
    [MemberData(nameof(Engines.All), MemberType = typeof(Engines))]
    public async Task The_arrow_keys_move_through_the_suggestions_and_enter_takes_one(string engine)
    {
        Assert.SkipWhen(site.SkipReason is not null, site.SkipReason ?? string.Empty);
        await site.RunAsync(engine, async page =>
        {
            List<IRequest> asked = [];
            await page.RouteAsync(Geocode(), async route =>
            {
                lock (asked)
                {
                    asked.Add(route.Request);
                }

                await route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = 200,
                    ContentType = "application/json",
                    Body = $$"""{"available":true,"suggestions":["{{Millbrook}}","{{Falls}}"]}""",
                });
            });

            await page.GoAsync("/search");
            ILocator field = page.Locator("#nearAddress");
            ILocator list = page.Locator("#nearAddress-suggestions");
            ILocator first = page.Locator("#nearAddress-option-0");
            ILocator second = page.Locator("#nearAddress-option-1");

            // The script makes the field a combobox over the empty list.
            await Assertions.Expect(field).ToHaveAttributeAsync("role", "combobox");
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-controls", "nearAddress-suggestions");
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-expanded", "false");
            await Assertions.Expect(list).ToHaveAttributeAsync("role", "listbox");

            // Typed, then a pause: the list opens with nothing active, and the count is said.
            await field.PressSequentiallyAsync("12 Main St");
            await Assertions.Expect(second).ToHaveTextAsync(Falls);
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-expanded", "true");
            await Assertions.Expect(field).Not.ToHaveAttributeAsync("aria-activedescendant", new Regex("."));
            await Assertions.Expect(page.Locator("#nearAddress-suggested")).ToHaveTextAsync("Addresses that match: 2");

            // Down, down, down wraps to the first; up goes back round to the last. Focus never leaves the field.
            await field.PressAsync("ArrowDown");
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-activedescendant", "nearAddress-option-0");
            await Assertions.Expect(first).ToHaveAttributeAsync("aria-selected", "true");
            await field.PressAsync("ArrowDown");
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-activedescendant", "nearAddress-option-1");
            await Assertions.Expect(first).ToHaveAttributeAsync("aria-selected", "false");
            await field.PressAsync("ArrowDown");
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-activedescendant", "nearAddress-option-0");
            await field.PressAsync("ArrowUp");
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-activedescendant", "nearAddress-option-1");
            await Assertions.Expect(field).ToBeFocusedAsync();

            // Enter takes it, and doesn't send the form.
            string before = page.Url;
            await field.PressAsync("Enter");
            await Assertions.Expect(field).ToHaveValueAsync(Falls);
            await Assertions.Expect(list).ToBeHiddenAsync();
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-expanded", "false");
            await Assertions.Expect(field).Not.ToHaveAttributeAsync("aria-activedescendant", new Regex("."));
            page.Url.ShouldBe(before, "Enter on an option takes it instead of searching");

            // Escape closes the list and leaves what's typed; the down arrow opens it again.
            await field.FillAsync("");
            await field.PressSequentiallyAsync("12 Main Street");
            await Assertions.Expect(first).ToBeVisibleAsync();
            await field.PressAsync("Escape");
            await Assertions.Expect(list).ToBeHiddenAsync();
            await Assertions.Expect(field).ToHaveValueAsync("12 Main Street");
            await field.PressAsync("ArrowDown");
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-activedescendant", "nearAddress-option-0");

            // A click takes one, and the field keeps focus.
            await first.ClickAsync();
            await Assertions.Expect(field).ToHaveValueAsync(Millbrook);
            await Assertions.Expect(field).ToBeFocusedAsync();
            await Assertions.Expect(list).ToBeHiddenAsync();

            // Asked on the site's own origin, without cookies or a referrer.
            IRequest[] questions;
            lock (asked)
            {
                questions = [.. asked];
            }

            questions.ShouldNotBeEmpty();
            foreach (IRequest question in questions)
            {
                Dictionary<string, string> headers = await question.AllHeadersAsync();
                headers.ShouldNotContainKey("cookie");
                headers.ShouldNotContainKey("referer");
                new Uri(question.Url).Host.ShouldBe(site.BaseUrl.Host);
            }
        });
    }

    [Theory]
    [MemberData(nameof(Engines.All), MemberType = typeof(Engines))]
    public async Task Without_suggestions_enter_still_searches(string engine)
    {
        Assert.SkipWhen(site.SkipReason is not null, site.SkipReason ?? string.Empty);
        await site.RunAsync(engine, async page =>
        {
            await page.RouteAsync(Geocode(), route => route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = """{"available":false,"suggestions":[]}""",
            }));

            await page.GoAsync("/search");
            ILocator field = page.Locator("#nearAddress");
            await Assertions.Expect(field).ToHaveAttributeAsync("role", "combobox");
            await field.PressSequentiallyAsync("12 Nowhere Lane");
            await field.PressAsync("ArrowDown");
            await Assertions.Expect(field).ToHaveAttributeAsync("aria-expanded", "false");
            await field.PressAsync("Enter");
            await page.ArrivedAsync(new Regex("[?&]nearAddress=12(\\+|%20)Nowhere(\\+|%20)Lane"));
        });
    }

    [GeneratedRegex("/api/v1/geocode\\?")]
    private static partial Regex Geocode();
}

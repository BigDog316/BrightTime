using System.Net;
using BrightTime.Ui.Shared.Pages;
using Bunit;
using Microsoft.AspNetCore.Components.Web;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// The app's search, pressed (D198). The address field is a combobox (D194): typing that pauses
/// asks for the county's matches (D192), the arrows move through them, Enter takes one, Escape
/// closes the list, and the search then goes near the address taken. A misspelt search says what
/// it searched instead (D197).
/// </summary>
public sealed class SearchPressTests : ScreenPressTests
{
    private const string Suggestions = """{"available":true,"suggestions":["12 Mill Street, Kettleton","12 Mill Road, Fenwick Hollow"]}""";

    private const string Corrected = """
        {"items":[],"nextCursor":null,
         "notices":[{"key":"finder.notice.corrected","args":{"text":"robotics"}}]}
        """;

    [Fact]
    public async Task An_address_typed_is_suggested_moved_through_and_taken_then_searched_near()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "public/listings", FakeApi.Results)
            .Json(HttpMethod.Get, "geocode", Suggestions);
        await StartAsync(api);
        IRenderedComponent<Search> screen = Render<Search>();
        await screen.Find("button.filters-toggle").ClickAsync(new MouseEventArgs());

        // Too short to ask: nothing is asked and nothing shown.
        await screen.Find("#nearAddress").InputAsync("12 Mi");
        screen.Find("#nearAddress-suggestions").HasAttribute("hidden").ShouldBeTrue();

        // Long enough: once typing pauses, the county's matches open the list.
        await screen.Find("#nearAddress").InputAsync("12 Mill");
        screen.WaitForAssertion(() => screen.FindAll("#nearAddress-suggestions [role=option]").Count.ShouldBe(2));
        api.SentTo(HttpMethod.Get, "geocode").ShouldHaveSingleItem().Query.ShouldBe("?q=12%20Mill");
        screen.Find("#nearAddress").GetAttribute("aria-expanded").ShouldBe("true");
        screen.Find("#nearAddress-suggestions").HasAttribute("hidden").ShouldBeFalse();
        screen.Find("#nearAddress").HasAttribute("aria-activedescendant").ShouldBeFalse("nothing is chosen until an arrow is pressed");

        // The arrows move through them, wrapping round.
        await screen.Find("#nearAddress").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        screen.Find("#nearAddress").GetAttribute("aria-activedescendant").ShouldBe("nearAddress-option-0");
        await screen.Find("#nearAddress").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        screen.Find("#nearAddress").GetAttribute("aria-activedescendant").ShouldBe("nearAddress-option-1");
        screen.Find("#nearAddress-option-1").GetAttribute("aria-selected").ShouldBe("true");
        await screen.Find("#nearAddress").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        screen.Find("#nearAddress").GetAttribute("aria-activedescendant").ShouldBe("nearAddress-option-0");
        await screen.Find("#nearAddress").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowUp" });

        // Enter takes the one the arrows are on, and closes the list.
        await screen.Find("#nearAddress").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        screen.Find("#nearAddress").GetAttribute("value").ShouldBe("12 Mill Road, Fenwick Hollow");
        screen.Find("#nearAddress").GetAttribute("aria-expanded").ShouldBe("false");
        screen.FindAll("#nearAddress-suggestions [role=option]").ShouldBeEmpty();

        // The search goes near it.
        await screen.Find("section#filters button.primary").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => api.SentTo(HttpMethod.Get, "public/listings").Count.ShouldBe(2));
        api.SentTo(HttpMethod.Get, "public/listings")[^1].Query.ShouldContain("nearAddress=12%20Mill%20Road%2C%20Fenwick%20Hollow");
    }

    [Fact]
    public async Task Escape_closes_the_list_and_a_press_on_an_option_takes_it()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "public/listings", FakeApi.Results)
            .Json(HttpMethod.Get, "geocode", Suggestions);
        await StartAsync(api);
        IRenderedComponent<Search> screen = Render<Search>();
        await screen.Find("button.filters-toggle").ClickAsync(new MouseEventArgs());

        await screen.Find("#nearAddress").InputAsync("12 Mill");
        screen.WaitForAssertion(() => screen.FindAll("#nearAddress-suggestions [role=option]").Count.ShouldBe(2));
        await screen.Find("#nearAddress").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        screen.Find("#nearAddress").GetAttribute("aria-expanded").ShouldBe("false");
        screen.Find("#nearAddress-suggestions").HasAttribute("hidden").ShouldBeTrue();

        // Typed on, the list comes back; a press takes an option as Enter would.
        await screen.Find("#nearAddress").InputAsync("12 Mill S");
        screen.WaitForAssertion(() => screen.Find("#nearAddress").GetAttribute("aria-expanded").ShouldBe("true"));
        await screen.Find("#nearAddress-option-0").ClickAsync(new MouseEventArgs());
        screen.Find("#nearAddress").GetAttribute("value").ShouldBe("12 Mill Street, Kettleton");
        screen.Find("#nearAddress").GetAttribute("aria-expanded").ShouldBe("false");
    }

    [Fact]
    public async Task A_misspelt_search_says_what_it_searched_instead()
    {
        using FakeApi api = SignedIn()
            .On(HttpMethod.Get, "public/listings", r => FakeApi.Respond(HttpStatusCode.OK,
                r.RequestUri!.Query.Contains("q=robtics", StringComparison.Ordinal) ? Corrected : FakeApi.Results));
        await StartAsync(api);
        IRenderedComponent<Search> screen = Render<Search>();
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Robotics Club"));
        screen.FindAll("p.notice").ShouldBeEmpty();

        await screen.Find("#q").ChangeAsync("robtics");
        await screen.Find("form[role=search]").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent
            .Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal)
            .ShouldBe("Nothing matched what was typed, so these are the results for “robotics”."));
        api.SentTo(HttpMethod.Get, "public/listings")[^1].Query.ShouldStartWith("?q=robtics");
    }
}

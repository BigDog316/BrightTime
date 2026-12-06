using System.Net;
using System.Text.Json;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.Platform;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using F = BrightTime.Ui.Shared.Tests.OfflineFieldTests;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// A field assignment pressed (D200): taken onto the phone, a place recorded with its photo, taken
/// back, sent, and the assignment finished. What the form is missing is said before anything is
/// kept, and a refusal is said beside the button it was for.
/// </summary>
public sealed class AssignmentPressTests : ScreenPressTests
{
    private const string TooMany = "Too many tries. Wait a minute, then try again.";

    private async Task<IRenderedComponent<Assignment>> AssignmentAsync(FakeApi api)
    {
        await StartAsync(api);
        IRenderedComponent<Assignment> screen = Render<Assignment>(p => p.Add(c => c.Id, F.Assignment));
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Parks survey"));
        return screen;
    }

    private static AngleSharp.Dom.IElement Labelled<TComponent>(IRenderedComponent<TComponent> screen, string label, string control)
        where TComponent : IComponent =>
        screen.FindAll("label").Where(l => l.TextContent.Contains(label, StringComparison.Ordinal)).ShouldHaveSingleItem().QuerySelector(control)!;

    [Fact]
    public async Task A_place_recorded_on_the_phone_can_be_taken_back_or_sent_with_its_photo()
    {
        Services.AddSingleton<IFieldLocation>(new F.Standing());
        Services.AddSingleton<IPhotoCapture>(new F.Camera());
        (FakeApi api, F.Server server) = F.Fake();
        using (api)
        {
            IRenderedComponent<Assignment> screen = await AssignmentAsync(api);

            await Button(screen, "Take it onto this phone").ClickAsync(new MouseEventArgs());
            screen.WaitForAssertion(() => Button(screen, "Save on this phone"));

            await RecordAsync(screen, "Swings by the river");
            screen.WaitForAssertion(() => screen.Find("p[role=status]").TextContent.ShouldBe("Saved Swings by the river on this phone."));
            Labelled(screen, "Its name", "input").GetAttribute("value").ShouldBe("", "the form is ready for the next place");
            Shown(screen).ShouldContain("1 record waiting to send");

            await Button(screen, "Take it back").ClickAsync(new MouseEventArgs());
            screen.WaitForAssertion(() => screen.FindAll("button").Where(b => b.TextContent.Trim() == "Take it back").ShouldBeEmpty());
            Shown(screen).ShouldNotContain("waiting to send");

            await RecordAsync(screen, "Swings by the river");
            screen.WaitForAssertion(() => Button(screen, "Send now"));
            await Button(screen, "Send now").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => Shown(screen).ShouldContain("Sent 1 record. Sent 1 photo."));
            JsonElement sent = server.Batches.ShouldHaveSingleItem().GetProperty("observations").EnumerateArray().ShouldHaveSingleItem();
            sent.GetProperty("kind").GetString().ShouldBe("new_asset");
            sent.GetProperty("name").GetString().ShouldBe("Swings by the river");
            sent.GetProperty("assetKind").GetString().ShouldBe("park");
            sent.GetProperty("features").EnumerateArray().Select(f => f.GetGuid()).ShouldBe(new[] { F.Benches });
            sent.GetProperty("note").GetString().ShouldBe("By the willow.");
            sent.GetProperty("latitude").GetDouble().ShouldBe(42.1003);
            server.Photos.ShouldHaveSingleItem().Value.ShouldBe(F.Photo);
            Shown(screen).ShouldNotContain("Waiting on this phone");
        }
    }

    /// <summary>A new place filled in, with a feature, a note and a photo, and saved.</summary>
    private static async Task RecordAsync(IRenderedComponent<Assignment> screen, string name)
    {
        await Labelled(screen, "Its name", "input").ChangeAsync(new ChangeEventArgs { Value = name });
        await Labelled(screen, "What kind of place", "select").ChangeAsync(new ChangeEventArgs { Value = "park" });
        await Labelled(screen, "Benches", "input").ChangeAsync(new ChangeEventArgs { Value = true });
        await Labelled(screen, "Anything else", "textarea").ChangeAsync(new ChangeEventArgs { Value = "By the willow." });
        await Button(screen, "Take a photo").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Photo taken."));
        await Button(screen, "Save on this phone").ClickAsync(new MouseEventArgs());
    }

    [Fact]
    public async Task What_the_form_is_missing_is_said_and_nothing_filled_in_is_lost()
    {
        Services.AddSingleton<IFieldLocation>(new Lost());
        (FakeApi api, _) = F.Fake();
        using (api)
        {
            IRenderedComponent<Assignment> screen = await AssignmentAsync(api);
            await Button(screen, "Take it onto this phone").ClickAsync(new MouseEventArgs());
            screen.WaitForAssertion(() => Button(screen, "Save on this phone"));

            await Button(screen, "Save on this phone").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => screen.Find("p.notice.error[role=alert]").TextContent.ShouldBe(
                "Give the place's name and kind, or choose it from the list."));

            await Labelled(screen, "Its name", "input").ChangeAsync(new ChangeEventArgs { Value = "Swings by the river" });
            await Labelled(screen, "What kind of place", "select").ChangeAsync(new ChangeEventArgs { Value = "park" });
            await Button(screen, "Save on this phone").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => screen.Find("p.notice.error[role=alert]").TextContent.ShouldBe(
                "The phone couldn't find where you are. Turn on location, step outside if you can, and try again."));
            Labelled(screen, "Its name", "input").GetAttribute("value").ShouldBe("Swings by the river");
            Shown(screen).ShouldNotContain("waiting to send", Case.Sensitive, "nothing is kept without a position");

            await Labelled(screen, "A place on the list, as it is", "input").ChangeAsync(new ChangeEventArgs { Value = "confirm_asset" });
            await Button(screen, "Save on this phone").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => screen.Find("p.notice.error[role=alert]").TextContent.ShouldBe(
                "Give the place's name and kind, or choose it from the list.", "a place on the list has to be chosen"));
        }
    }

    [Fact]
    public async Task Taking_and_finishing_are_sent_and_their_refusals_said_beside_their_buttons()
    {
        int bundles = 0;
        bool refuseFinish = true;
        bool finished = false;
        (FakeApi api, _) = F.Fake();
        using (api)
        {
            api.On(HttpMethod.Get, "field/assignments", _ => FakeApi.Respond(HttpStatusCode.OK,
                    "[" + F.AssignmentJson.Replace("\"state\":\"assigned\"", finished ? "\"state\":\"submitted\"" : "\"state\":\"in_progress\"", StringComparison.Ordinal) + "]"))
                .On(HttpMethod.Get, $"field/assignments/{F.Assignment}/bundle", _ => ++bundles == 2
                    ? FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited")
                    : FakeApi.Respond(HttpStatusCode.OK, F.Bundle))
                .On(HttpMethod.Post, $"field/assignments/{F.Assignment}/submit", _ =>
                {
                    if (refuseFinish)
                    {
                        return FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited");
                    }

                    finished = true;
                    return FakeApi.Respond(HttpStatusCode.NoContent);
                });
            IRenderedComponent<Assignment> screen = await AssignmentAsync(api);

            await Button(screen, "Take it onto this phone").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => Button(screen, "Take it onto this phone").PreviousElementSibling!.TextContent.Trim().ShouldBe(TooMany));

            await Button(screen, "I've finished").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => Button(screen, "I've finished").PreviousElementSibling!.TextContent.Trim().ShouldBe(TooMany));
            screen.FindAll("[role=alert]").Count.ShouldBe(2, "each beside its own button");

            refuseFinish = false;
            await Button(screen, "I've finished").ClickAsync(new MouseEventArgs());

            screen.WaitForAssertion(() => screen.FindAll("button").Where(b => b.TextContent.Trim() == "I've finished").ShouldBeEmpty());
            Shown(screen).ShouldContain("Submitted");
            api.SentTo(HttpMethod.Post, $"field/assignments/{F.Assignment}/submit").Count.ShouldBe(2);
        }
    }

    /// <summary>A phone that can't find where it is.</summary>
    private sealed class Lost : IFieldLocation
    {
        public Task<GeoFix?> FixAsync(CancellationToken cancellationToken = default) => Task.FromResult<GeoFix?>(null);
    }
}

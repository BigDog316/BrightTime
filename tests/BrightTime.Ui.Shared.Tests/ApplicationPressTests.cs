using System.Net;
using System.Text.Json;
using BrightTime.Ui.Shared.Pages;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using A = BrightTime.Ui.Shared.Tests.ApplyScreenTests;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// Applying, pressed (D199): starting an application for the young person chosen, its answers,
/// a waiver signed by name, what is shared and until when, sending it, and an offered place taken.
/// What is chosen and typed is what each press sends; the screen says what came back, and a
/// refusal, the server's or the screen's own, is said there with what was typed kept.
/// </summary>
public sealed class ApplicationPressTests : ScreenPressTests
{
    private const string Kai = "a0a00000-0000-0000-0000-0000000000a4";

    private static readonly string TwoYoung = A.Household.Replace("\"members\":[", $$"""
            "members":[
              {"id":"{{Kai}}","role":"child","firstName":"Kai","lastName":"Okoro","preferredName":null,"dateOfBirth":"2016-09-01","grade":4,
               "pronouns":null,"relationship":"son","neighbourhoodId":null,"supportNeeds":[],"accountUserId":null},
            """, StringComparison.Ordinal);

    private static FakeApi Listing(string household) => A.SignedIn()
        .Json(HttpMethod.Get, "public/listings/rowing-camp", A.ListingJson("builtin"))
        .Json(HttpMethod.Get, "public/listings/rowing-camp/eligibility", A.Rules)
        .Json(HttpMethod.Get, "family-profile", household);

    // ---- starting ----------------------------------------------------------------------------

    [Fact]
    public async Task Starting_sends_the_young_person_chosen_and_opens_the_draft()
    {
        using FakeApi api = Listing(TwoYoung).Json(HttpMethod.Post, "applications", A.Application("draft"), HttpStatusCode.Created);
        await StartAsync(api);
        IRenderedComponent<Apply> screen = Render<Apply>(p => p.Add(c => c.Slug, "rowing-camp"));
        screen.WaitForAssertion(() => screen.FindAll("input[name=member]").Count.ShouldBe(2));
        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeTrue("two to choose from, and none chosen");

        await screen.Find($"input[value='{A.Ada}']").ChangeAsync(true);
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe($"/applications/{A.ApplicationId}"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "applications").ShouldHaveSingleItem().Body);
        (body.RootElement.GetProperty("listingId").GetString(), body.RootElement.GetProperty("memberId").GetString()).ShouldBe((A.ListingId, A.Ada));
    }

    [Fact]
    public async Task A_refused_start_says_why_and_one_already_started_opens_with_the_same_key_sent_each_time()
    {
        bool exists = false;
        using FakeApi api = Listing(A.Household)
            .On(HttpMethod.Post, "applications", _ => FakeApi.Problem(HttpStatusCode.Conflict, exists ? "application.exists" : "application.listing"))
            .Json(HttpMethod.Get, "applications", $$"""
                [{"id":"a9a90000-0000-0000-0000-0000000009a8","listingId":"{{A.ListingId}}","listingTitle":"Rowing Camp","memberId":"{{A.Ada}}","memberFirstName":"Adaeze",
                  "status":"withdrawn","startedAt":"2026-09-01T12:00:00Z","submittedAt":null},
                 {"id":"{{A.ApplicationId}}","listingId":"{{A.ListingId}}","listingTitle":"Rowing Camp","memberId":"{{A.Ada}}","memberFirstName":"Adaeze",
                  "status":"submitted","startedAt":"2026-10-28T12:00:00Z","submittedAt":"2026-10-28T13:00:00Z"}]
                """);
        await StartAsync(api);
        IRenderedComponent<Apply> screen = Render<Apply>(p => p.Add(c => c.Slug, "rowing-camp"));
        screen.WaitForAssertion(() => screen.Find("form"));
        screen.Find($"input[value='{A.Ada}']").HasAttribute("checked").ShouldBeTrue("the only young person is chosen already");
        string before = Address;

        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim().ShouldBe("That activity isn't open for applications."));
        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeFalse();
        Address.ShouldBe(before);

        // Already started for them: the live one opens, not the one withdrawn.
        exists = true;
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => Address.ShouldBe($"/applications/{A.ApplicationId}"));
        api.Requests.Where(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/applications", StringComparison.Ordinal))
            .Select(r => r.Headers.GetValues("Idempotency-Key").Single()).Distinct().ShouldHaveSingleItem().ShouldStartWith("app-");
    }

    // ---- a draft -----------------------------------------------------------------------------

    [Fact]
    public async Task The_answers_given_are_what_the_save_sends()
    {
        using FakeApi api = A.Draft().Json(HttpMethod.Patch, $"applications/{A.ApplicationId}", A.Application("draft"));
        await StartAsync(api);
        IRenderedComponent<ApplicationDetail> screen = Render<ApplicationDetail>(p => p.Add(c => c.Id, Guid.Parse(A.ApplicationId)));
        screen.WaitForAssertion(() => screen.Find("#q-school_name").GetAttribute("value").ShouldBe("PS 12"));

        await screen.Find("#q-school_name").ChangeAsync(" PS 14 ");
        await screen.Find("#q-household_income").ChangeAsync("52000.50");
        await screen.FindAll("input[name=q-tshirt]")[0].ChangeAsync(true);
        await screen.Find("section[aria-labelledby=questions] input[type=checkbox]").ChangeAsync(true);
        await screen.Find("section[aria-labelledby=questions] form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("section[aria-labelledby=questions] p.notice[role=status]").TextContent.ShouldBe("Answers saved."));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Patch, $"applications/{A.ApplicationId}").ShouldHaveSingleItem().Body);
        JsonElement answers = body.RootElement.GetProperty("answers");
        answers.GetProperty("school_name").GetString().ShouldBe("PS 14");
        answers.GetProperty("household_income").GetDecimal().ShouldBe(52000.50m);
        answers.GetProperty("tshirt").GetString().ShouldBe("small");
        answers.GetProperty("photo_release").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Sending_asks_for_what_is_missing_first_then_sends_the_waiver_the_answers_and_what_is_shared()
    {
        bool signed = false;
        using FakeApi api = A.Draft()
            .Json(HttpMethod.Patch, $"applications/{A.ApplicationId}", A.Application("draft"))
            .On(HttpMethod.Post, $"applications/{A.ApplicationId}/waivers/{A.WaiverId}/sign", _ =>
            {
                signed = true;
                return FakeApi.Respond(HttpStatusCode.NoContent);
            })
            .On(HttpMethod.Get, $"applications/{A.ApplicationId}/waivers", _ => FakeApi.Respond(HttpStatusCode.OK,
                signed ? A.Waivers.Replace("\"signedAt\":null", "\"signedAt\":\"2026-12-06T10:00:00Z\"", StringComparison.Ordinal) : A.Waivers))
            .Json(HttpMethod.Post, $"applications/{A.ApplicationId}/submit", A.Application("submitted"));
        await StartAsync(api);
        IRenderedComponent<ApplicationDetail> screen = Render<ApplicationDetail>(p => p.Add(c => c.Id, Guid.Parse(A.ApplicationId)));
        screen.WaitForAssertion(() => Button(screen, "Send the application"));

        // A required consent unticked: said beside it and above Send, and nothing is sent.
        await Button(screen, "Send the application").ClickAsync(new MouseEventArgs());
        screen.Find("p.notice[role=alert]").TextContent.ShouldBe("Answer every required question first.");
        screen.Find("#q-photo_release-missing").TextContent.ShouldBe("Answer this question to send the application.");
        api.Sent.Where(s => s.Method != HttpMethod.Get && s.Path.StartsWith("applications", StringComparison.Ordinal)).ShouldBeEmpty();

        // Ticked, the waiver is next.
        await screen.Find("section[aria-labelledby=questions] input[type=checkbox]").ChangeAsync(true);
        await Button(screen, "Send the application").ClickAsync(new MouseEventArgs());
        screen.Find("p.notice[role=alert]").TextContent.ShouldBe("Sign every waiver that must be signed first.");
        screen.FindAll("#q-photo_release-missing").ShouldBeEmpty();

        // Signed by name.
        string sign = "#sign-" + A.WaiverId.Replace("-", "", StringComparison.Ordinal);
        await screen.Find(sign).ChangeAsync(" Kofi Okoro ");
        await Button(screen, "Sign").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Signed on "));
        using (JsonDocument waiver = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"applications/{A.ApplicationId}/waivers/{A.WaiverId}/sign").ShouldHaveSingleItem().Body))
        {
            (waiver.RootElement.GetProperty("typedName").GetString(), waiver.RootElement.GetProperty("hash").GetString()).ShouldBe(("Kofi Okoro", "c0ffee"));
        }

        // Contacts shared too, until the end of a day chosen; then sent.
        await screen.FindAll("section[aria-labelledby=share] input[type=checkbox]:not([disabled])")[4].ChangeAsync(true);
        await screen.Find("#until").ChangeAsync("2027-01-31");
        await Button(screen, "Send the application").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("dl.facts").TextContent.ShouldContain("Sent"));
        screen.FindAll("#until").ShouldBeEmpty("a sent application is no longer a draft");
        api.SentTo(HttpMethod.Patch, $"applications/{A.ApplicationId}").Count.ShouldBe(1, "the answers are saved as they're sent");
        using JsonDocument submit = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"applications/{A.ApplicationId}/submit").ShouldHaveSingleItem().Body);
        submit.RootElement.GetProperty("shareFields").EnumerateArray().Select(f => f.GetString()).ShouldBe(["member_names", "contacts"]);
        DateTimeOffset until = submit.RootElement.GetProperty("shareExpiresAt").GetDateTimeOffset();
        until.ShouldBe(new DateTimeOffset(new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Unspecified)), "through the whole of the day chosen");
    }

    [Fact]
    public async Task A_refused_send_is_said_beside_it_and_the_answers_stay()
    {
        using FakeApi api = A.Draft()
            .Json(HttpMethod.Get, $"applications/{A.ApplicationId}/waivers", A.Waivers.Replace("\"signedAt\":null", "\"signedAt\":\"2026-12-06T10:00:00Z\"", StringComparison.Ordinal))
            .Json(HttpMethod.Patch, $"applications/{A.ApplicationId}", A.Application("draft"))
            .On(HttpMethod.Post, $"applications/{A.ApplicationId}/submit", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "application.ineligible"));
        await StartAsync(api);
        IRenderedComponent<ApplicationDetail> screen = Render<ApplicationDetail>(p => p.Add(c => c.Id, Guid.Parse(A.ApplicationId)));
        screen.WaitForAssertion(() => screen.Find("#q-school_name"));

        await screen.Find("#q-school_name").ChangeAsync("PS 14");
        await screen.Find("section[aria-labelledby=questions] input[type=checkbox]").ChangeAsync(true);
        await Button(screen, "Send the application").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("section[aria-labelledby=share] + [role=alert]").TextContent.Trim()
            .ShouldBe("This young person doesn't meet this activity's requirements."));
        screen.Find("#q-school_name").GetAttribute("value").ShouldBe("PS 14");
        screen.Find("dl.facts").TextContent.ShouldContain("Not sent yet");
        Button(screen, "Send the application").HasAttribute("disabled").ShouldBeFalse();
    }

    [Fact]
    public async Task A_draft_deleted_asks_first_then_goes_back_to_the_list()
    {
        using FakeApi api = A.Draft().Json(HttpMethod.Post, $"applications/{A.ApplicationId}/withdraw", "", HttpStatusCode.NoContent);
        await StartAsync(api);
        IRenderedComponent<ApplicationDetail> screen = Render<ApplicationDetail>(p => p.Add(c => c.Id, Guid.Parse(A.ApplicationId)));
        screen.WaitForAssertion(() => Button(screen, "Delete this draft"));

        await Button(screen, "Delete this draft").ClickAsync(new MouseEventArgs());
        api.SentTo(HttpMethod.Post, $"applications/{A.ApplicationId}/withdraw").ShouldBeEmpty();
        await Button(screen, "Yes, delete it").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Address.ShouldBe("/applications"));
        api.SentTo(HttpMethod.Post, $"applications/{A.ApplicationId}/withdraw").Count.ShouldBe(1);
    }

    // ---- an offer ----------------------------------------------------------------------------

    [Fact]
    public async Task An_offered_place_taken_says_it_is_theirs_and_a_refusal_says_why()
    {
        bool gone = true;
        using FakeApi api = A.SignedIn()
            .Json(HttpMethod.Get, $"applications/{A.ApplicationId}", A.Application("offered"))
            .Json(HttpMethod.Get, $"applications/{A.ApplicationId}/form", A.Form)
            .Json(HttpMethod.Get, $"applications/{A.ApplicationId}/fees", $$"""{"applicationId":"{{A.ApplicationId}}","householdSize":3,"fees":[]}""")
            .Json(HttpMethod.Get, $"applications/{A.ApplicationId}/payments", "[]")
            .On(HttpMethod.Post, $"applications/{A.ApplicationId}/offer/accept", _ => gone
                ? FakeApi.Problem(HttpStatusCode.Conflict, "application.no_offer")
                : FakeApi.Respond(HttpStatusCode.OK, A.Application("accepted")));
        await StartAsync(api);
        IRenderedComponent<ApplicationDetail> screen = Render<ApplicationDetail>(p => p.Add(c => c.Id, Guid.Parse(A.ApplicationId)));
        screen.WaitForAssertion(() => Button(screen, "Take the place"));

        await Button(screen, "Take the place").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe("There's no seat on offer for this application."));
        screen.FindAll("p.notice[role=status]").ShouldBeEmpty();

        gone = false;
        await Button(screen, "Take the place").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("The place is yours."));
        screen.Find("dl.facts").TextContent.ShouldContain("Accepted");
        screen.FindAll("[role=alert]").ShouldBeEmpty("the refusal before is gone");
        screen.FindAll("section[aria-labelledby=offer]").ShouldBeEmpty();
    }
}

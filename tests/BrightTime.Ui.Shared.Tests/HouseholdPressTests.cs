using System.Globalization;
using System.Net;
using System.Text.Json;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.Platform;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// The household and child screens, pressed (D199): the household's details, a person in it with
/// their support needs and account, a contact, a child profile and its consents, and where the
/// feed searches from. What is filled in is what each save sends, the screen says what came back,
/// and a refusal is said on the screen with what was typed kept.
/// </summary>
public sealed class HouseholdPressTests : ScreenPressTests
{
    private const string Ife = "a0a00000-0000-0000-0000-0000000000a3";
    private const string Contact = "c0c00000-0000-0000-0000-0000000000c0";
    private const string ChildId = "c41d0000-0000-0000-0000-000000000001";
    private const string LinkId = "c41d0000-0000-0000-0000-0000000000aa";

    private static FakeApi Family() => SignedIn().Json(HttpMethod.Get, "children", "[]");

    private static string Member(string id, string role, string first, string? preferred, string? born, int? grade, string needs = "[]", string? account = null) => $$"""
        {"id":"{{id}}","role":"{{role}}","firstName":"{{first}}","lastName":"Okoro","preferredName":{{Text(preferred)}},"dateOfBirth":{{Text(born)}},
         "grade":{{(grade is { } g ? g.ToString(CultureInfo.InvariantCulture) : "null")}},"pronouns":null,"relationship":null,"neighbourhoodId":null,
         "supportNeeds":{{needs}},"accountUserId":{{Text(account)}}}
        """;

    private static string Text(string? value) => value is null ? "null" : $"\"{value}\"";

    // ---- the household -----------------------------------------------------------------------

    [Fact]
    public async Task The_households_details_are_what_its_save_sends()
    {
        using FakeApi api = Family()
            .Json(HttpMethod.Get, "family-profile", HouseholdScreenTests.Household)
            .Json(HttpMethod.Put, "family-profile", HouseholdScreenTests.Household
                .Replace("\"householdSize\":3", "\"householdSize\":4", StringComparison.Ordinal)
                .Replace("\"primaryLanguage\":\"es\"", "\"primaryLanguage\":null", StringComparison.Ordinal)
                .Replace("\"needsInterpreter\":true", "\"needsInterpreter\":false", StringComparison.Ordinal));
        await StartAsync(api);
        IRenderedComponent<HouseholdHome> screen = Render<HouseholdHome>();
        screen.WaitForAssertion(() => screen.Find("#size").GetAttribute("value").ShouldBe("3"));

        await screen.Find("#size").ChangeAsync("4");
        await screen.Find("#language").ChangeAsync("");
        await screen.Find("input[type=checkbox]").ChangeAsync(false);
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form p.notice.success").TextContent.ShouldBe("Saved."));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, "family-profile").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("householdSize").GetInt32().ShouldBe(4);
        body.RootElement.GetProperty("primaryLanguage").ValueKind.ShouldBe(JsonValueKind.Null);
        body.RootElement.GetProperty("needsInterpreter").GetBoolean().ShouldBeFalse();
        screen.Find("#size").GetAttribute("value").ShouldBe("4");
    }

    [Fact]
    public async Task A_refused_household_says_why_and_keeps_what_was_typed()
    {
        using FakeApi api = Family()
            .Json(HttpMethod.Get, "family-profile", HouseholdScreenTests.Household)
            .On(HttpMethod.Put, "family-profile", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "family.household_size"));
        await StartAsync(api);
        IRenderedComponent<HouseholdHome> screen = Render<HouseholdHome>();
        screen.WaitForAssertion(() => screen.Find("#size"));

        await screen.Find("#size").ChangeAsync("40");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim().ShouldBe("Enter a household size from 1 to 30."));
        screen.Find("#size").GetAttribute("value").ShouldBe("40");
        screen.FindAll("form p.notice.success").ShouldBeEmpty();
        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeFalse();
    }

    // ---- a person ----------------------------------------------------------------------------

    [Fact]
    public async Task The_first_person_added_saves_the_household_then_sends_what_was_filled_in()
    {
        using FakeApi api = Family()
            .On(HttpMethod.Get, "family-profile", _ => FakeApi.Problem(HttpStatusCode.NotFound, "family.no_profile"))
            .Json(HttpMethod.Put, "family-profile", """{"id":"f0f00000-0000-0000-0000-0000000000f0","householdSize":null,"primaryLanguage":null,"needsInterpreter":false,"members":[],"contacts":[]}""")
            .Json(HttpMethod.Post, "family-profile/members", Member(Ife, "child", "Ife", null, "2017-05-06", 3));
        await StartAsync(api);
        IRenderedComponent<HouseholdPerson> screen = Render<HouseholdPerson>();

        await screen.Find("#role").ChangeAsync("child");
        await screen.Find("#first").ChangeAsync(" Ife ");
        await screen.Find("#last").ChangeAsync("Okoro");
        await screen.Find("#born").ChangeAsync("2017-05-06");
        await screen.Find("#grade").ChangeAsync("3");
        await screen.Find("#relationship").ChangeAsync("son");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe($"/household/members/{Ife}?added=1"));
        api.SentTo(HttpMethod.Put, "family-profile").Count.ShouldBe(1, "a household to add them to");
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "family-profile/members").ShouldHaveSingleItem().Body);
        JsonElement sent = body.RootElement;
        (sent.GetProperty("role").GetString(), sent.GetProperty("firstName").GetString(), sent.GetProperty("lastName").GetString())
            .ShouldBe(("child", "Ife", "Okoro"));
        (sent.GetProperty("dateOfBirth").GetString(), sent.GetProperty("grade").GetInt32(), sent.GetProperty("relationship").GetString())
            .ShouldBe(("2017-05-06", 3, "son"));
        sent.GetProperty("preferredName").ValueKind.ShouldBe(JsonValueKind.Null, "left empty, sent as none");
    }

    [Fact]
    public async Task A_young_persons_details_support_needs_and_account_each_save_what_was_chosen()
    {
        string allergy = """[{"id":"5a5a0000-0000-0000-0000-00000000005a","kind":"allergy","detail":"Peanuts","shareWithProviders":true}]""";
        string twoNeeds = """
            [{"id":"5a5a0000-0000-0000-0000-00000000005a","kind":"allergy","detail":"Peanuts","shareWithProviders":true},
             {"id":"5a5a0000-0000-0000-0000-00000000005b","kind":"medication","detail":"Inhaler","shareWithProviders":false}]
            """;
        using FakeApi api = Family()
            .Json(HttpMethod.Get, "family-profile", HouseholdScreenTests.Household)
            .Json(HttpMethod.Put, $"family-profile/members/{HouseholdScreenTests.Ada}",
                Member(HouseholdScreenTests.Ada, "youth", "Adaeze", "Addy", "2011-03-04", 9, allergy, HouseholdScreenTests.Me))
            .Json(HttpMethod.Put, $"family-profile/members/{HouseholdScreenTests.Ada}/support-needs",
                Member(HouseholdScreenTests.Ada, "youth", "Adaeze", "Addy", "2011-03-04", 9, twoNeeds, HouseholdScreenTests.Me))
            .Json(HttpMethod.Put, $"family-profile/members/{HouseholdScreenTests.Ada}/account",
                Member(HouseholdScreenTests.Ada, "youth", "Adaeze", "Addy", "2011-03-04", 9, twoNeeds));
        await StartAsync(api);
        IRenderedComponent<HouseholdPerson> screen = Render<HouseholdPerson>(p => p.Add(c => c.Id, Guid.Parse(HouseholdScreenTests.Ada)));
        screen.WaitForAssertion(() => screen.Find("#preferred").GetAttribute("value").ShouldBe("Ada"));

        // Their details.
        await screen.Find("#preferred").ChangeAsync("Addy");
        await screen.Find("#grade").ChangeAsync("");
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => screen.Find("form p.notice.success").TextContent.ShouldBe("Saved."));
        using (JsonDocument details = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"family-profile/members/{HouseholdScreenTests.Ada}").ShouldHaveSingleItem().Body))
        {
            details.RootElement.GetProperty("preferredName").GetString().ShouldBe("Addy");
            details.RootElement.GetProperty("grade").ValueKind.ShouldBe(JsonValueKind.Null);
            details.RootElement.GetProperty("dateOfBirth").GetString().ShouldBe("2011-03-04", "the date loaded goes back as it came");
        }

        // A second need, kept from the providers.
        await Button(screen, "Add a need").ClickAsync(new MouseEventArgs());
        await screen.Find("#need-kind-1").ChangeAsync("medication");
        await screen.Find("#need-detail-1").ChangeAsync(" Inhaler ");
        await Button(screen, "Save support needs").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Support needs saved."));
        using (JsonDocument needs = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"family-profile/members/{HouseholdScreenTests.Ada}/support-needs").ShouldHaveSingleItem().Body))
        {
            needs.RootElement.GetProperty("needs").EnumerateArray()
                .Select(n => (n.GetProperty("kind").GetString(), n.GetProperty("detail").GetString(), n.GetProperty("shareWithProviders").GetBoolean()))
                .ShouldBe([("allergy", "Peanuts", true), ("medication", "Inhaler", false)]);
        }

        // Their attendance and badges no longer go to the parent's account.
        screen.Find("#link").GetAttribute("value").ShouldBe(HouseholdScreenTests.Me);
        await screen.Find("#link").ChangeAsync("");
        await screen.Find("section[aria-labelledby=account] button").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Not linked to an account yet."));
        using JsonDocument link = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"family-profile/members/{HouseholdScreenTests.Ada}/account").ShouldHaveSingleItem().Body);
        link.RootElement.GetProperty("userId").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_refused_person_says_why_and_keeps_what_was_typed_and_removing_asks_first()
    {
        using FakeApi api = Family()
            .Json(HttpMethod.Get, "family-profile", HouseholdScreenTests.Household)
            .On(HttpMethod.Put, $"family-profile/members/{HouseholdScreenTests.Ada}", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "family.member_birth_date"))
            .Json(HttpMethod.Delete, $"family-profile/members/{HouseholdScreenTests.Ada}", "", HttpStatusCode.NoContent);
        await StartAsync(api);
        IRenderedComponent<HouseholdPerson> screen = Render<HouseholdPerson>(p => p.Add(c => c.Id, Guid.Parse(HouseholdScreenTests.Ada)));
        screen.WaitForAssertion(() => screen.Find("#born"));

        await screen.Find("#born").ChangeAsync("2031-01-01");
        await screen.Find("#first").ChangeAsync("Adaeze Ngozi");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim()
            .ShouldBe("Enter a date of birth that isn't in the future. Every child and teen needs one."));
        (screen.Find("#born").GetAttribute("value"), screen.Find("#first").GetAttribute("value")).ShouldBe(("2031-01-01", "Adaeze Ngozi"));
        screen.FindAll("form p.notice.success").ShouldBeEmpty();

        // Removing asks first; cancelling sends nothing.
        await Button(screen, "Remove from household").ClickAsync(new MouseEventArgs());
        await Button(screen, "Cancel").ClickAsync(new MouseEventArgs());
        api.SentTo(HttpMethod.Delete, $"family-profile/members/{HouseholdScreenTests.Ada}").ShouldBeEmpty();
        await Button(screen, "Remove from household").ClickAsync(new MouseEventArgs());
        await Button(screen, "Yes, remove").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Address.ShouldBe("/household"));
        api.SentTo(HttpMethod.Delete, $"family-profile/members/{HouseholdScreenTests.Ada}").Count.ShouldBe(1);
    }

    // ---- a contact ---------------------------------------------------------------------------

    [Fact]
    public async Task A_contact_added_sends_what_was_filled_in_and_goes_back_to_the_household()
    {
        using FakeApi api = Family()
            .Json(HttpMethod.Get, "family-profile", HouseholdScreenTests.Household)
            .Json(HttpMethod.Post, "family-profile/contacts", """{"id":"c0c00000-0000-0000-0000-0000000000c1","name":"Ama Mensah","relationship":"neighbour","phone":"518-555-0199","email":null,"isEmergency":false,"canPickUp":true}""");
        await StartAsync(api);
        IRenderedComponent<HouseholdContactForm> screen = Render<HouseholdContactForm>();

        await screen.Find("#name").ChangeAsync(" Ama Mensah ");
        await screen.Find("#relationship").ChangeAsync("neighbour");
        await screen.Find("#phone").ChangeAsync("518-555-0199");
        await screen.Find("#email").ChangeAsync("  ");
        await screen.FindAll("input[type=checkbox]")[0].ChangeAsync(false);
        await screen.FindAll("input[type=checkbox]")[1].ChangeAsync(true);
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe("/household"));
        api.SentTo(HttpMethod.Put, "family-profile").ShouldBeEmpty("the household is already saved");
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "family-profile/contacts").ShouldHaveSingleItem().Body);
        JsonElement sent = body.RootElement;
        (sent.GetProperty("name").GetString(), sent.GetProperty("relationship").GetString(), sent.GetProperty("phone").GetString())
            .ShouldBe(("Ama Mensah", "neighbour", "518-555-0199"));
        sent.GetProperty("email").ValueKind.ShouldBe(JsonValueKind.Null);
        (sent.GetProperty("isEmergency").GetBoolean(), sent.GetProperty("canPickUp").GetBoolean()).ShouldBe((false, true));
    }

    [Fact]
    public async Task A_refused_contact_says_why_and_stays_and_removing_one_asks_first()
    {
        using FakeApi api = Family()
            .Json(HttpMethod.Get, "family-profile", HouseholdScreenTests.Household)
            .On(HttpMethod.Put, $"family-profile/contacts/{Contact}", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "family.contact_phone"))
            .Json(HttpMethod.Delete, $"family-profile/contacts/{Contact}", "", HttpStatusCode.NoContent);
        await StartAsync(api);
        IRenderedComponent<HouseholdContactForm> screen = Render<HouseholdContactForm>(p => p.Add(c => c.Id, Guid.Parse(Contact)));
        screen.WaitForAssertion(() => screen.Find("#phone").GetAttribute("value").ShouldBe("518-555-0100"));
        string before = Address;

        await screen.Find("#phone").ChangeAsync("12");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim().ShouldBe("Enter a phone number with 7 to 15 digits."));
        screen.Find("#phone").GetAttribute("value").ShouldBe("12");
        Address.ShouldBe(before);

        await Button(screen, "Remove this contact").ClickAsync(new MouseEventArgs());
        await Button(screen, "Yes, remove").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Address.ShouldBe("/household"));
        api.SentTo(HttpMethod.Delete, $"family-profile/contacts/{Contact}").Count.ShouldBe(1);
    }

    // ---- a child profile ---------------------------------------------------------------------

    [Fact]
    public async Task A_child_added_sends_the_name_birth_month_and_relationship_and_opens_its_profile()
    {
        int year = DateTime.UtcNow.Year - 8;
        using FakeApi api = Family().Json(HttpMethod.Post, "children", Child($"{year}-03", consents: "[]"));
        await StartAsync(api);
        IRenderedComponent<AddChild> screen = Render<AddChild>();
        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeTrue("no birth month yet");

        await screen.Find("#name").ChangeAsync(" Nia ");
        await screen.Find("#month").ChangeAsync("3");
        await screen.Find("#year").ChangeAsync(year.ToString(CultureInfo.InvariantCulture));
        await screen.Find("#relationship").ChangeAsync("legal_guardian");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe($"/family/{ChildId}?added=1"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "children").ShouldHaveSingleItem().Body);
        (body.RootElement.GetProperty("givenName").GetString(), body.RootElement.GetProperty("birthMonth").GetString(), body.RootElement.GetProperty("relationship").GetString())
            .ShouldBe(("Nia", $"{year}-03", "legal_guardian"));
    }

    [Fact]
    public async Task A_refused_child_says_why_and_keeps_what_was_typed()
    {
        using FakeApi api = Family().On(HttpMethod.Post, "children", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "consent.email_unconfirmed"));
        await StartAsync(api);
        IRenderedComponent<AddChild> screen = Render<AddChild>();

        await screen.Find("#name").ChangeAsync("Nia");
        await screen.Find("#month").ChangeAsync("3");
        await screen.Find("#year").ChangeAsync((DateTime.UtcNow.Year - 8).ToString(CultureInfo.InvariantCulture));
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe("Confirm your email address before adding a child."));
        screen.Find("#name").GetAttribute("value").ShouldBe("Nia");
        screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeFalse();
    }

    [Fact]
    public async Task Consent_is_given_against_the_words_read_and_the_profile_is_handed_to_the_email_typed()
    {
        bool given = false;
        const string Disclosures = """
            [{"scope":"media","version":"2026-11","text":"Photos and videos of your child may be shared with the program.","hash":"d15c","methods":["signed_form"],"availableUnder13":true}]
            """;
        using FakeApi api = Family()
            .On(HttpMethod.Get, $"children/{ChildId}", _ => FakeApi.Respond(HttpStatusCode.OK, Child("2012-01", given
                ? """[{"scope":"media","method":"signed_form","grantedAt":"2026-12-06T10:00:00Z"}]"""
                : "[]")))
            .Json(HttpMethod.Get, "consent/disclosures", Disclosures)
            .On(HttpMethod.Post, $"children/{ChildId}/consents", _ =>
            {
                given = true;
                return FakeApi.Respond(HttpStatusCode.Created, """{"scope":"media","method":"signed_form","grantedAt":"2026-12-06T10:00:00Z"}""");
            })
            .Json(HttpMethod.Post, $"children/{ChildId}/claim", "", HttpStatusCode.Accepted);
        await StartAsync(api);
        IRenderedComponent<ChildProfile> screen = Render<ChildProfile>(p => p.Add(c => c.Id, Guid.Parse(ChildId)));
        screen.WaitForAssertion(() => Button(screen, "Read and give consent"));

        // The words are shown before the consent can be given, and their hash is what's sent.
        await Button(screen, "Read and give consent").ClickAsync(new MouseEventArgs());
        screen.Find("p.disclosure").TextContent.ShouldBe("Photos and videos of your child may be shared with the program.");
        await Button(screen, "I agree. Give consent").ClickAsync(new MouseEventArgs());
        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Consent given"));
        using (JsonDocument consent = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"children/{ChildId}/consents").ShouldHaveSingleItem().Body))
        {
            (consent.RootElement.GetProperty("scope").GetString(), consent.RootElement.GetProperty("disclosureHash").GetString()).ShouldBe(("media", "d15c"));
        }

        // Thirteen or over: handed to the email typed.
        await screen.Find("#claim-email").ChangeAsync(" nia@example.net ");
        await screen.Find("form").SubmitAsync();
        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Done. We'll email ⁨nia@example.net⁩ to say what to do next."));
        using JsonDocument claim = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"children/{ChildId}/claim").ShouldHaveSingleItem().Body);
        claim.RootElement.GetProperty("email").GetString().ShouldBe("nia@example.net");
    }

    [Fact]
    public async Task A_refused_hand_over_says_why_and_keeps_the_email()
    {
        using FakeApi api = Family()
            .Json(HttpMethod.Get, $"children/{ChildId}", Child("2012-01", consents: "[]"))
            .Json(HttpMethod.Get, "consent/disclosures", "[]")
            .On(HttpMethod.Post, $"children/{ChildId}/claim", _ => FakeApi.Problem(HttpStatusCode.UnprocessableEntity, "consent.claim_needs_consent"));
        await StartAsync(api);
        IRenderedComponent<ChildProfile> screen = Render<ChildProfile>(p => p.Add(c => c.Id, Guid.Parse(ChildId)));
        screen.WaitForAssertion(() => screen.Find("#claim-email"));

        await screen.Find("#claim-email").ChangeAsync("nia@example.net");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Give consent for this profile before handing it over."));
        screen.Find("#claim-email").GetAttribute("value").ShouldBe("nia@example.net");
    }

    // ---- where the feed searches from --------------------------------------------------------

    private const string Hoods = """
        [{"code":"mill","name":"Mill District","listingCount":3,"centre":{"longitude":-73.80,"latitude":42.65}},
         {"code":"pond","name":"Pond Hill","listingCount":5,"centre":{"longitude":-73.70,"latitude":42.70}}]
        """;

    [Fact]
    public async Task The_nearest_neighbourhood_is_chosen_from_the_phone_and_saved_with_the_distance_kept()
    {
        Services.AddSingleton<ILocationProvider>(new Here(new GeoPoint(42.701, -73.702)));
        using FakeApi api = Family()
            .Json(HttpMethod.Get, "public/neighbourhoods", Hoods)
            .Json(HttpMethod.Get, "me/search-preferences", """{"nearNeighbourhood":"mill","maxDistanceMetres":5000}""")
            .Json(HttpMethod.Put, "me/search-preferences", """{"nearNeighbourhood":"pond","maxDistanceMetres":5000}""");
        await StartAsync(api);
        IRenderedComponent<HomeArea> screen = Render<HomeArea>();
        screen.WaitForAssertion(() => screen.Find("#hood").GetAttribute("value").ShouldBe("mill"));

        await Button(screen, "Use my location").ClickAsync(new MouseEventArgs());
        screen.Find("p.hint[role=status]").TextContent.ShouldBe("Showing the ⁨Pond Hill⁩ area, the closest to you.");
        screen.Find("#hood").GetAttribute("value").ShouldBe("pond");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => Address.ShouldBe("/"));
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, "me/search-preferences").ShouldHaveSingleItem().Body);
        body.RootElement.GetProperty("nearNeighbourhood").GetString().ShouldBe("pond");
        body.RootElement.GetProperty("maxDistanceMetres").GetInt32().ShouldBe(5000, "the route sets both; the distance chosen before stays (found here, D199)");
    }

    [Fact]
    public async Task A_refused_place_is_said_beside_the_save_and_keeps_the_choice()
    {
        using FakeApi api = Family()
            .Json(HttpMethod.Get, "public/neighbourhoods", Hoods)
            .Json(HttpMethod.Get, "me/search-preferences", """{"nearNeighbourhood":null,"maxDistanceMetres":null}""")
            .On(HttpMethod.Put, "me/search-preferences", _ => FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited"));
        await StartAsync(api);
        IRenderedComponent<HomeArea> screen = Render<HomeArea>();
        screen.WaitForAssertion(() => screen.Find("#hood"));
        string before = Address;

        await screen.Find("#hood").ChangeAsync("pond");
        await screen.Find("form").SubmitAsync();

        screen.WaitForAssertion(() => screen.Find("form [role=alert]").TextContent.Trim().ShouldBe("Too many tries. Wait a minute, then try again."));
        screen.FindAll("[role=alert] button").ShouldBeEmpty("trying again is the save, not a reload that drops the choice (found here, D199)");
        screen.Find("#hood").GetAttribute("value").ShouldBe("pond");
        Address.ShouldBe(before);
    }

    private static string Child(string birthMonth, string consents) => $$"""
        {"id":"{{ChildId}}","givenName":"Nia","birthMonth":"{{birthMonth}}","accountKind":"child","status":"active",
         "link":{"id":"{{LinkId}}","relationship":"parent","status":"verified","verificationMethod":"signed_form","verifiedAt":"2026-11-01T12:00:00Z"},
         "consents":{{consents}},
         "capabilities":{"isUnder13":false,"hasAccountConsent":true,"canSelfEnroll":false,"canPostInCommunity":false,"canUploadMedia":false,
                         "canPublishShowcase":false,"canReceiveSms":false,"canBeMessagedByOrganisation":false} }
        """;

    /// <summary>The phone's position, always the same.</summary>
    private sealed class Here(GeoPoint point) : ILocationProvider
    {
        public Task<GeoPoint?> CurrentAsync(CancellationToken cancellationToken = default) => Task.FromResult<GeoPoint?>(point);
    }
}

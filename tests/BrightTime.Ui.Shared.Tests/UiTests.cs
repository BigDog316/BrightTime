using System.Net;
using BrightTime.Localisation;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.Platform;
using BrightTime.Ui.Shared.State;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>The screens' logic, and two screens rendered to HTML from a stand-in API.</summary>
public sealed class UiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_search_writes_only_the_filters_that_are_set()
    {
        new SearchFilters().ToQuery().ShouldBeEmpty();
        new SearchFilters
        {
            Text = " art & music ",
            Kinds = ["program", "event"],
            Categories = ["arts"],
            Age = 14,
            FreeOnly = true,
            NearNeighbourhood = "hood-downtown",
            Sort = SearchFilters.Soonest,
        }.ToQuery("abc", 10).ShouldBe("q=art%20%26%20music&kind=program&kind=event&category=arts&age=14&free=true&nearNeighbourhood=hood-downtown&sort=soonest&cursor=abc&limit=10");
        new SearchFilters { Kinds = ["job"], DropIn = true, Age = 15 }.Count.ShouldBe(3);
    }

    [Fact]
    public void A_search_near_a_school_or_an_address_sends_its_radius_and_one_near_neither_does_not()
    {
        Guid school = Guid.Parse("0198f000-0000-7000-8000-0000000000c1");
        new SearchFilters { NearSchool = school, RadiusMetres = 2000, Sort = SearchFilters.Nearest }.ToQuery()
            .ShouldBe("nearSchool=0198f000-0000-7000-8000-0000000000c1&radiusM=2000&sort=nearest");
        new SearchFilters { NearAddress = " 12 Mill St ", RadiusMetres = 5000 }.ToQuery().ShouldBe("nearAddress=12%20Mill%20St&radiusM=5000");
        new SearchFilters { RadiusMetres = 5000 }.ToQuery().ShouldBeEmpty();
        new SearchFilters { NearAddress = "12 Mill St", RadiusMetres = 5000 }.Count.ShouldBe(1, "the radius is part of the place");
    }

    [Fact]
    public void The_filter_sheet_keeps_one_place_and_a_radius_only_with_a_school_or_an_address()
    {
        Guid school = Guid.Parse("0198f000-0000-7000-8000-0000000000c1");
        PlaceChoice place = new();
        place.ChooseNeighbourhood("hood-downtown");
        place.Radius = "2000";
        place.TakesRadius.ShouldBeFalse();
        SearchFilters inHood = place.ApplyTo(new SearchFilters());
        inHood.NearNeighbourhood.ShouldBe("hood-downtown");
        inHood.RadiusMetres.ShouldBeNull();

        place.ChooseSchool(school.ToString());
        place.Neighbourhood.ShouldBeEmpty();
        SearchFilters nearSchool = place.ApplyTo(new SearchFilters());
        nearSchool.NearNeighbourhood.ShouldBeNull();
        nearSchool.NearSchool.ShouldBe(school);
        nearSchool.RadiusMetres.ShouldBe(2000);

        place.ChooseAddress(" 12 Mill St ");
        place.School.ShouldBeEmpty();
        SearchFilters nearAddress = place.ApplyTo(new SearchFilters());
        nearAddress.NearSchool.ShouldBeNull();
        nearAddress.NearAddress.ShouldBe("12 Mill St");

        // Emptying a field leaves the others be; choosing a neighbourhood clears the address.
        place.ChooseSchool("");
        place.Address.ShouldBe(" 12 Mill St ");
        place.ChooseNeighbourhood("hood-downtown");
        place.Address.ShouldBeEmpty();

        place.Clear();
        place.ApplyTo(new SearchFilters()).Count.ShouldBe(0);
    }

    [Fact]
    public void Only_an_address_the_server_refused_is_shown_beside_the_address()
    {
        SearchFilters.IsAddressRefused(new ApiProblem("about:blank", "Bad", 400, new Dictionary<string, string[]> { ["nearAddress"] = ["Not found."] })).ShouldBeTrue();
        SearchFilters.IsAddressRefused(new ApiProblem("about:blank", "Bad", 400, new Dictionary<string, string[]> { ["age"] = ["No."] })).ShouldBeFalse();
        SearchFilters.IsAddressRefused(new ApiProblem("about:blank", "Down", 503)).ShouldBeFalse();
        SearchFilters.IsAddressRefused(null).ShouldBeFalse();
    }

    [Fact]
    public async Task An_address_in_two_places_comes_back_to_choose_from_and_the_choice_goes_with_the_address()
    {
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Get, "public/listings", """
                {"type":"urn:brighttime:problem:validation","title":"Some values are not valid.","status":400,
                 "errors":{"nearAddress":["Found in more than one place in the county."]},
                 "nearAddressChoices":["12 Main Street, Millbrook","Main Street, Eastfield"],"traceId":"00-abc"}
                """, HttpStatusCode.BadRequest);
        await using ServiceProvider app = api.Services();
        await app.GetRequiredService<AppState>().StartAsync(Ct);

        PlaceChoice place = new();
        place.ChooseAddress("12 Main St");
        ApiResult<Page<ListingSummary>> asked = await app.GetRequiredService<BrightTimeApi>().SearchAsync(place.ApplyTo(new SearchFilters()), ct: Ct);

        SearchFilters.IsAddressRefused(asked.Problem).ShouldBeTrue();
        string[] choices = [.. SearchFilters.AddressChoices(asked.Problem)];
        choices.ShouldBe(["12 Main Street, Millbrook", "Main Street, Eastfield"]);
        SearchFilters.AddressChoices(new ApiProblem("about:blank", "Bad", 400, new Dictionary<string, string[]> { ["nearAddress"] = ["Not found."] })).ShouldBeEmpty();

        place.ChooseAddressPlace(choices[0]);
        place.ApplyTo(new SearchFilters()).ToQuery().ShouldBe("nearAddress=12%20Main%20St&addressChoice=12%20Main%20Street%2C%20Millbrook");

        // The same address kept, as the field rebinds it, keeps the choice; another address forgets it.
        place.ChooseAddress("12 Main St ");
        place.AddressChoice.ShouldBe(choices[0]);
        place.ChooseAddress("14 Main St");
        place.ApplyTo(new SearchFilters()).ToQuery().ShouldBe("nearAddress=14%20Main%20St");
    }

    [Fact]
    public async Task The_search_screen_asks_for_the_county_schools_and_searches_near_no_place_at_first()
    {
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Get, "public/listings", FakeApi.Results)
            .Json(HttpMethod.Get, "public/neighbourhoods", "[]")
            .Json(HttpMethod.Get, "public/taxonomy/category", "[]")
            .Json(HttpMethod.Get, "public/schools", """[{"id":"0198f000-0000-7000-8000-0000000000c1","name":"Fenwick Hollow Middle","location":{"longitude":-73.8,"latitude":41.2}}]""");

        string html = await RenderAsync<Search>(api);

        api.Requests.ShouldContain(r => r.RequestUri!.AbsolutePath.EndsWith("/public/schools", StringComparison.Ordinal));
        HttpRequestMessage search = api.Requests.First(r => r.RequestUri!.AbsolutePath.EndsWith("/public/listings", StringComparison.Ordinal));
        search.RequestUri!.Query.ShouldNotContain("near");
        html.ShouldContain("Robotics Club");
    }

    [Fact]
    public void Only_this_sites_app_paths_are_opened_from_a_link()
    {
        AppLinks links = new();
        links.Open(new Uri("https://kettle.example.org/account/reset?token=x")).ShouldBeFalse();
        links.Take().ShouldBeNull();

        links.Open(new Uri("https://kettle.example.org/app/guardian-links/7a1c0000-0000-0000-0000-000000000001/verify#token=abc")).ShouldBeTrue();
        links.Take().ShouldBe("/app/guardian-links/7a1c0000-0000-0000-0000-000000000001/verify#token=abc");
        links.Take().ShouldBeNull("a link is opened once");
    }

    [Fact]
    public void The_nearest_neighbourhood_is_chosen_on_the_device()
    {
        NeighbourhoodSummary[] hoods =
        [
            new("north", "North", 3, new Coordinate(-73.80, 42.70)),
            new("south", "South", 5, new Coordinate(-73.80, 42.60)),
        ];

        Nearest.Neighbourhood(hoods, new GeoPoint(42.62, -73.79)).Code.ShouldBe("south");
        Nearest.Metres(new GeoPoint(42.60, -73.80), new GeoPoint(42.70, -73.80)).ShouldBe(11_119, tolerance: 20);
    }

    [Fact]
    public async Task Problems_are_worded_in_the_apps_language_never_in_the_servers_english()
    {
        using FakeApi api = new FakeApi().Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant);
        await using ServiceProvider app = api.Services();
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        app.GetRequiredService<AppState>().ChooseLocale("es");
        Text t = app.GetRequiredService<Text>();

        Words.Problem(t, new ApiProblem("urn:brighttime:problem:consent.token_invalid", "English title", 403)).ShouldBe(t["error.consent.token_invalid"]);
        Words.Problem(t, ApiProblem.Offline).ShouldBe(t["app.error.offline"]);
        Words.Problem(t, new ApiProblem("urn:brighttime:problem:no.such_code", "English title", 409)).ShouldBe(t["site.error.body"]);
        Words.Problem(t, new ApiProblem("urn:brighttime:problem:no.such_code", "English title", 409)).ShouldNotContain("English");
    }

    [Fact]
    public async Task A_clearance_refusal_says_what_is_missing_and_expired_and_who_can_record_it()
    {
        const string Org = "0a0a0000-0000-0000-0000-00000000000a";
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
            .Json(HttpMethod.Get, "me", FakeApi.Me("adult"))
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
            .Json(HttpMethod.Get, $"org/{Org}/attendance/meetings", """
                {"type":"urn:brighttime:problem:clearances.not_current","title":"English title","status":403,
                 "missing":["mandated_reporter_training","a_kind_from_a_newer_server"],"expired":["background_check"],"traceId":"00-abc"}
                """, HttpStatusCode.Forbidden);
        await using ServiceProvider app = api.Services();
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        (await app.GetRequiredService<AppSession>().SignInAsync("staff@example.net", "pw", Ct)).ShouldBeNull();
        Text t = app.GetRequiredService<Text>();

        ApiProblem problem = (await app.GetRequiredService<BrightTimeApi>().MeetingsAsync(Guid.Parse(Org), Ct)).Problem.ShouldNotBeNull();
        problem.Code.ShouldBe(ApiProblem.UnclearedCode);
        problem.Argument("missing").ShouldBe(["mandated_reporter_training", "a_kind_from_a_newer_server"]);
        problem.Argument("traceId").ShouldBeEmpty("the framework's own members aren't arguments");

        string said = Words.Problem(t, problem);
        said.ShouldBe("You aren't cleared to work with young people here, so their records are closed to you. "
            + "Not on file: Mandated reporter training. Expired: Background check. "
            + "An owner or admin can record your clearances on the Staff page.");
        said.ShouldNotContain("English");
        said.ShouldNotContain("a_kind_from_a_newer_server");
    }

    [Fact]
    public async Task A_busy_opening_says_the_answers_are_kept_and_when_to_try_again()
    {
        const string Application = "0b0b0000-0000-0000-0000-00000000000b";
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
            .Json(HttpMethod.Get, "me", FakeApi.Me("adult"))
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
            .Json(HttpMethod.Post, $"applications/{Application}/submit", """
                {"type":"urn:brighttime:problem:registration.busy","title":"English title","status":503,"retryAfter":20,"traceId":"00-abc"}
                """, HttpStatusCode.ServiceUnavailable);
        await using ServiceProvider app = api.Services();
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        (await app.GetRequiredService<AppSession>().SignInAsync("family@example.net", "pw", Ct)).ShouldBeNull();
        Text t = app.GetRequiredService<Text>();

        ApiProblem problem = (await app.GetRequiredService<BrightTimeApi>().SubmitApplicationAsync(Guid.Parse(Application), [], null, Ct)).Problem.ShouldNotBeNull();
        problem.Code.ShouldBe(ApiProblem.RegistrationBusyCode);
        problem.RetryAfter(15).ShouldBe(20);
        Words.Problem(t, problem).ShouldBe("Lots of families are applying right now. Your answers are kept; try again in 20 seconds.");

        // An older server's problem without the seconds still says something sensible.
        Words.Problem(t, new ApiProblem("urn:brighttime:problem:registration.busy", null, 503)).ShouldEndWith("try again in 15 seconds.");
    }

    [Fact]
    public async Task Only_a_refused_password_reads_as_a_wrong_password()
    {
        using FakeApi api = new FakeApi().Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant);
        await using ServiceProvider app = api.Services();
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        Text t = app.GetRequiredService<Text>();

        Words.SignInFailed(t, new ApiProblem("https://tools.ietf.org/html/rfc6749#section-5.2", "Those details did not work.", 400)).ShouldBe(t["app.sign_in.failed"]);
        // Found on the emulator: a gateway that lost the API (502) told a young person their password was wrong.
        Words.SignInFailed(t, new ApiProblem(ApiProblem.UnreadableType, null, 502)).ShouldBe(t["site.error.body"]);
        Words.SignInFailed(t, new ApiProblem("about:blank", "Internal Server Error", 500)).ShouldBe(t["site.error.body"]);
        Words.SignInFailed(t, ApiProblem.Offline).ShouldBe(t["app.error.offline"]);
        Words.SignInFailed(t, new ApiProblem("about:blank", null, 429)).ShouldBe(t["app.error.too_many"]);
    }

    [Fact]
    public void The_age_question_reads_the_younger_way_as_the_server_does()
    {
        DateOnly today = new(2026, 10, 20);
        Words.IsUnder13(2013, 10, today).ShouldBeTrue("born late in October 2013, they may not be 13 until the 31st");
        Words.IsUnder13(2013, 9, today).ShouldBeFalse();
        Words.BirthMonth(2013, 9).ShouldBe("2013-09");
    }

    [Fact]
    public async Task Home_shows_what_starts_soonest_and_the_way_in_to_someone_signed_out()
    {
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Get, "public/listings", FakeApi.Results);
        string html = await RenderAsync<Home>(api);

        html.ShouldContain("Robotics Club");
        html.ShouldContain("Create an account");
        html.ShouldContain("starts in 2 days", Case.Insensitive);
        html.ShouldNotContain("no.such.key");
    }

    [Fact]
    public async Task Account_lists_a_young_persons_capabilities_as_the_server_gave_them()
    {
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
            .Json(HttpMethod.Get, "me", FakeApi.Me("youth"))
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities);
        string html = await RenderAsync<Account>(api, signIn: true);

        html.ShouldContain("You can sign up for programs yourself.");
        html.ShouldContain("You can&#x27;t upload photos yet.");
        html.ShouldContain("signed out when you close the app");
    }

    [Fact]
    public async Task The_attendance_screen_lists_todays_meetings_at_each_organisation_the_person_works_for()
    {
        const string Org = "0a0a0000-0000-0000-0000-00000000000a";
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
            .Json(HttpMethod.Get, "me", $$"""
                {"id":"0b3c8f5e-0000-0000-0000-000000000002","userName":"staff@example.net","accountKind":"adult","locale":null,"roles":["program_staff"],
                 "permissions":["attendance.view_roster","attendance.record","attendance.offline_sync"],"organisations":[{"organisationId":"{{Org}}","role":"staff"}]}
                """)
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
            .Json(HttpMethod.Post, "attendance/devices/contact", """{"registered":false,"wipe":false,"maxOfflineHours":72}""")
            .Json(HttpMethod.Get, $"org/{Org}/attendance/meetings", """
                [{"listingId":"1b1b0000-0000-0000-0000-00000000001b","title":"Robotics Club","startsAt":"2026-10-21T19:00:00Z","endsAt":"2026-10-21T20:00:00Z"}]
                """);
        string html = await RenderAsync<Pages.Attendance>(api, signIn: true);

        html.ShouldContain("Meetings today");
        html.ShouldContain("Robotics Club");
        html.ShouldContain("Take roster");
        html.ShouldNotContain("app.attendance");
    }

    [Fact]
    public async Task An_uncleared_staff_member_is_told_why_and_still_sees_the_other_organisations_meetings()
    {
        const string Cleared = "0a0a0000-0000-0000-0000-00000000000a";
        const string Uncleared = "0a0a0000-0000-0000-0000-00000000000c";
        using FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
            .Json(HttpMethod.Get, "me", $$"""
                {"id":"0b3c8f5e-0000-0000-0000-000000000002","userName":"staff@example.net","accountKind":"adult","locale":null,"roles":["program_staff"],
                 "permissions":["attendance.view_roster","attendance.record","attendance.offline_sync"],
                 "organisations":[{"organisationId":"{{Uncleared}}","role":"staff"},{"organisationId":"{{Cleared}}","role":"staff"}]}
                """)
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
            .Json(HttpMethod.Post, "attendance/devices/contact", """{"registered":false,"wipe":false,"maxOfflineHours":72}""")
            .Json(HttpMethod.Get, $"org/{Uncleared}/attendance/meetings", """
                {"type":"urn:brighttime:problem:clearances.not_current","title":"English title","status":403,"missing":["background_check"],"expired":[]}
                """, HttpStatusCode.Forbidden)
            .Json(HttpMethod.Get, $"org/{Cleared}/attendance/meetings", """
                [{"listingId":"1b1b0000-0000-0000-0000-00000000001b","title":"Robotics Club","startsAt":"2026-10-21T19:00:00Z","endsAt":"2026-10-21T20:00:00Z"}]
                """);
        string html = await RenderAsync<Pages.Attendance>(api, signIn: true);

        html.ShouldContain("role=\"alert\"");
        html.ShouldContain("Not on file: Background check.");
        html.ShouldContain("Robotics Club");
        html.ShouldNotContain("English title");
    }

    private static async Task<string> RenderAsync<TComponent>(FakeApi api, bool signIn = false)
        where TComponent : IComponent
    {
        await using ServiceProvider app = api.Services(s => s.AddSingleton<NavigationManager, TestNavigation>());
        await app.GetRequiredService<AppState>().StartAsync(Ct);
        if (signIn)
        {
            (await app.GetRequiredService<AppSession>().SignInAsync("teen@example.net", "pw", Ct)).ShouldBeNull();
        }

        await using HtmlRenderer renderer = new(app, app.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<TComponent>();
            await root.QuiescenceTask;
            return root.ToHtmlString();
        });
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://app.test/", "https://app.test/");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }
}

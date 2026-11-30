using System.Net;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// Surveys in the console and on the public page (D140). The county's organiser begins a resident
/// survey, adds a choice, a barriers question and a few words (a choice with one option refused),
/// moves one, and opens it; its link is shown. A visitor with no account answers on the public page:
/// words with an email are refused and what they chose kept; then their answers are taken and
/// thanked. The results page hides what's small. A youth survey isn't on the public page. A
/// provider's admin doesn't reach the surveys.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class SurveyConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task An_organiser_opens_a_survey_and_a_resident_answers_it_without_an_account()
    {
        RequireDatabase();
        string suffix = YouthEnrolment.Letters();

        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/surveys")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("surveys.");
        string title = "Weekends " + suffix;
        string made = (await organiser.PostAsync("/organiser/surveys", "create", ("kind", "resident_needs"), ("title", title))).Headers.Location!.PathAndQuery;
        made.ShouldEndWith("?done=created");
        string page = made[..made.IndexOf('?', StringComparison.Ordinal)];
        Guid survey = Guid.Parse(page[(page.LastIndexOf('/') + 1)..]);

        await organiser.GetAsync(page);
        organiser.Html.ShouldNotContain("surveys.");
        (await organiser.PostAsync(page, "add", ("qkind", "single"), ("text", "Where do you go?"), ("options", "Park"), ("required", "true"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(organiser.Html).ShouldContain("Give 2 to 12 different options");
        (await organiser.PostAsync(page, "add", ("qkind", "single"), ("text", "Where do you go?"), ("options", "Park\nLibrary\nNowhere"), ("required", "true")))
            .Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=added");
        await organiser.GetAsync(page);
        await organiser.PostAsync(page, "add", ("qkind", "barriers"), ("text", "What stops you?"), ("options", ""));
        await organiser.GetAsync(page);
        await organiser.PostAsync(page, "add", ("qkind", "text"), ("text", "What would you add?"), ("options", ""));
        await organiser.GetAsync(page);
        (await organiser.PostAsync(page, "up-q3")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=reordered");
        await organiser.GetAsync(page);
        string draft = Shown(organiser.Html);
        draft.IndexOf("What would you add?", StringComparison.Ordinal).ShouldBeLessThan(draft.IndexOf("What stops you?", StringComparison.Ordinal));
        (await organiser.PostAsync(page, "move-open")).Headers.Location!.PathAndQuery.ShouldBe($"{page}?done=moved");
        await organiser.GetAsync(page);
        Shown(organiser.Html).ShouldContain($"/surveys/{survey}");

        // A visitor answers with no account; words with an email are refused, their choice kept.
        using Browser visitor = db.NewBrowser();
        (await visitor.GetAsync($"/surveys/{survey}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        visitor.Html.ShouldNotContain("survey.page.");
        visitor.Html.ShouldNotContain("surveys.");
        Shown(visitor.Html).ShouldContain(title);
        Shown(visitor.Html).ShouldContain("Getting there");
        (await visitor.PostAsync($"/surveys/{survey}", "survey", ("q-q1", "o2"), ("q-q2", "transportation"), ("q-q3", "Email me at kid@example.net"), ("hood", ""), ("band", "15_17")))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        string refused = Shown(visitor.Html);
        refused.ShouldContain("Take out any phone number, email");
        refused.ShouldContain("value=\"o2\" checked");
        (await visitor.PostAsync($"/surveys/{survey}", "survey", ("q-q1", "o2"), ("q-q2", "transportation"), ("q-q2", "cost"), ("q-q3", "A skate park."), ("hood", ""), ("band", "15_17")))
            .Headers.Location!.PathAndQuery.ShouldBe($"/surveys/{survey}?sent=yes");
        await visitor.GetAsync($"/surveys/{survey}?sent=yes");
        Shown(visitor.Html).ShouldContain("Your answers are in.");
        (await db.ScalarAsync<long>("select count(*) from landscape.reported_barrier b join landscape.survey_response r on r.id = b.response_id where r.survey_id = @s", ("s", survey)))
            .ShouldBe(2);

        // The results hide what's small.
        (await organiser.GetAsync($"/organiser/surveys/{survey}/results")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("surveys.");
        string results = Shown(organiser.Html);
        results.ShouldContain("Fewer than");
        results.ShouldNotContain("A skate park.");
        results.ShouldContain("What gets in the way, by neighbourhood");

        // A youth survey isn't on the public page.
        string youth = (await organiser.PostAsync("/organiser/surveys", "create", ("kind", "youth_voice"), ("title", "Your say " + suffix))).Headers.Location!.PathAndQuery;
        Guid youthSurvey = Guid.Parse(youth[(youth.LastIndexOf('/') + 1)..youth.IndexOf('?', StringComparison.Ordinal)]);
        await visitor.GetAsync($"/surveys/{youthSurvey}");
        Shown(visitor.Html).ShouldContain("This survey isn't open");

        // A provider's admin doesn't reach the surveys.
        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage denied = await provider.GetAsync("/organiser/surveys");
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/access-denied");
    }
}

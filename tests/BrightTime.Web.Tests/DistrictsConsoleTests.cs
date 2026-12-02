using System.Net;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// District connections in the console (D158). Off for the county at first, with nothing to fill
/// in. An organiser turns them on and records a connection with its agreement; the page won't
/// offer them the switch, because they made the last change, and a second organiser switches it
/// on. Turning the county's switch off switches it off again. A provider's admin can't reach the page.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class DistrictsConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;
    private const string SecondOrganiser = "organiser2@kettle.example.org";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task One_organiser_records_a_connection_and_another_switches_it_on()
    {
        RequireDatabase();
        string name = "Kettle roster files " + Guid.NewGuid().ToString("N")[..8];
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/districts")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("[districts.");
        organiser.Html.ShouldContain("href=\"/organiser/districts\"");
        Shown(organiser.Html).ShouldContain("District connections are off.");
        organiser.Html.ShouldNotContain("name=\"new-name\"");

        (await organiser.PostAsync("/organiser/districts", "county", ("county", "on"))).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/districts?done=county_on");
        await organiser.GetAsync("/organiser/districts");
        organiser.Html.ShouldContain("name=\"new-name\"");
        Guid district = await db.ScalarAsync<Guid>("select id from platform.school_district order by name limit 1");
        (await organiser.PostAsync("/organiser/districts", "create",
                ("new-name", name), ("new-provider", "oneroster"), ("new-district", district.ToString()),
                ("new-address", "https://roster.example.org/ims/oneroster"),
                ("new-purpose", "Matching enrolled students to the county's free after-school places by school and grade."),
                ("new-element", "student_id"), ("new-element", "grade"),
                ("new-reference", "DPA-" + name), ("new-signed", today.AddDays(-5).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)), ("new-expires", today.AddYears(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))))
            .Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=created");
        Guid id = await db.ScalarAsync<Guid>("select id from integration.district_connection where display_name = @n", ("n", name));
        (await db.ScalarAsync<string>("select array_to_string(data_elements, ',') || ' ' || is_enabled from integration.district_connection where id = @id", ("id", id)))
            .ShouldBe("student_id,grade false");

        // Whoever recorded it isn't offered the switch.
        await organiser.GetAsync("/organiser/districts");
        string page = Shown(organiser.Html);
        page.ShouldContain(name);
        page.ShouldContain("someone else has to check it and switch it on");
        organiser.Html.ShouldNotContain($"value=\"on-{id}\"");

        using Browser second = db.NewBrowser();
        await second.SignInAsync(SecondOrganiser);
        await second.GetAsync("/organiser/districts");
        (await second.PostAsync("/organiser/districts", "on-" + id)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/districts?done=enabled");
        (await db.ScalarAsync<bool>("select is_enabled from integration.district_connection where id = @id", ("id", id))).ShouldBeTrue();

        // Turning the county's switch off switches it off.
        await second.GetAsync("/organiser/districts");
        (await second.PostAsync("/organiser/districts", "county", ("county", "off"))).Headers.Location!.PathAndQuery
            .ShouldBe("/organiser/districts?done=county_off");
        (await db.ScalarAsync<string>("select is_enabled || ' ' || switched_off_reason from integration.district_connection where id = @id", ("id", id)))
            .ShouldBe("false organiser");
        await second.GetAsync("/organiser/districts?done=county_off");
        Shown(second.Html).ShouldContain("every connection is switched off");

        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage denied = await provider.GetAsync("/organiser/districts");
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/access-denied");
    }
}

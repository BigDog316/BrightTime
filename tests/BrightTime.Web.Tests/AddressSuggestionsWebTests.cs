using System.Net;

namespace BrightTime.Web.Tests;

/// <summary>
/// The finder's address field and its suggestions (D192): with a geocoder set up, the field says
/// where to ask and the page has the empty list and the live count the script fills; the script
/// is loaded; the page still works as a plain form. The browser tests (AddressComboboxTests) run
/// the script (D194).
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class AddressSuggestionsWebTests(ConsoleFixture db)
{
    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    [Fact]
    public async Task The_address_field_asks_the_api_for_suggestions_and_has_where_to_show_them()
    {
        RequireDatabase();
        using Browser browser = db.NewBrowser();
        (await browser.GetAsync("/search")).StatusCode.ShouldBe(HttpStatusCode.OK);
        string html = browser.Html;

        html.ShouldContain("data-suggest=\"/api/v1/geocode\" data-suggest-min=\"6\"");
        html.ShouldContain("<ul class=\"address-suggestions\" id=\"nearAddress-suggestions\" role=\"listbox\" aria-label=\"Addresses that match\" hidden></ul>");
        html.ShouldNotContain("role=\"combobox\"", customMessage: "the script makes the field a combobox; without it the field is plain (D194)");
        html.ShouldContain("role=\"status\" id=\"nearAddress-suggested\" data-count-text=\"Addresses that match: {count}\"");
        html.ShouldMatch("<script src=\"address-suggest([.][a-z0-9]+)?[.]js\"></script>");
        html.ShouldContain("<form method=\"get\" action=\"/search\"");
    }
}

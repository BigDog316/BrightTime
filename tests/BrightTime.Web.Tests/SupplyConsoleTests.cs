using System.Net;
using System.Text;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// Supply against need in the console (D141). The county's organiser loads population figures: a
/// file with a bad line loads nothing and says which; a good one loads and works supply out again.
/// The supply page then shows the neighbourhood with its young people and seats per 1,000, by band,
/// and works it out again on request. A provider's admin reaches neither page.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class SupplyConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    private static (string, string, byte[], string) Csv(string text) => ("file", "figures.csv", Encoding.UTF8.GetBytes(text), "text/csv");

    [Fact]
    public async Task An_organiser_loads_figures_and_reads_supply_against_need()
    {
        RequireDatabase();
        string suffix = YouthEnrolment.Letters();
        Guid hood = Guid.NewGuid();
        string code = "supply-console-" + suffix;
        string name = "Supply console " + suffix;
        await db.ScalarAsync<int>(
            """
            insert into platform.neighbourhood (id, tenant_id, code, kind) values (@h, @t, @c, 'neighbourhood');
            insert into platform.neighbourhood_name (neighbourhood_id, locale, name) values (@h, 'en', @n);
            select 1;
            """,
            ("h", hood), ("t", db.Data.TenantId), ("c", code), ("n", name));
        try
        {
            using Browser organiser = db.NewBrowser();
            await organiser.SignInAsync(Organiser);
            (await organiser.GetAsync("/organiser/census")).StatusCode.ShouldBe(HttpStatusCode.OK);
            organiser.Html.ShouldNotContain("census.");
            string year = (DateTime.UtcNow.Year - 2).ToString(System.Globalization.CultureInfo.InvariantCulture);

            // A bad line, and nothing is loaded.
            (await organiser.PostFileAsync("/organiser/census", "load", Csv($"neighbourhood,age_band,population\n{code},6_8,100\n"), ("year", year), ("source", "acs5")))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            string refused = Shown(organiser.Html);
            refused.ShouldContain("Nothing was loaded. Rows with a problem: 1.");
            refused.ShouldContain("Line 2: The age band must be 5_9, 10_14, 15_17 or 5_17.");
            (await db.ScalarAsync<long>("select count(*) from landscape.census_denominator where neighbourhood_id = @h", ("h", hood))).ShouldBe(0);

            // A good one loads, and supply is worked out again.
            await organiser.GetAsync("/organiser/census");
            (await organiser.PostFileAsync("/organiser/census", "load",
                    Csv($"neighbourhood,age_band,population,margin_of_error\n{code},5_9,200,20\n{code},10_14,200,20\n{code},15_17,100,10\n"), ("year", year), ("source", "acs5")))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            string loaded = Shown(organiser.Html);
            loaded.ShouldContain("Loaded. Neighbourhoods: 1; figures: 4.");
            loaded.ShouldContain("American Community Survey, 5-year");

            // The supply page, all of school age and then one band.
            (await organiser.GetAsync("/organiser/supply")).StatusCode.ShouldBe(HttpStatusCode.OK);
            organiser.Html.ShouldNotContain("supply.");
            string page = Shown(organiser.Html);
            page.ShouldContain("Seats per 1,000");
            page.ShouldContain(name);
            page.ShouldContain("500 ± 30");
            page.ShouldContain("/organiser/census");
            await organiser.GetAsync("/organiser/supply?band=15_17");
            string band = Shown(organiser.Html);
            band.ShouldContain("15 to 17, All categories");
            band.ShouldContain("100 ± 10");

            // Its desert score, explained.
            (await organiser.GetAsync("/organiser/deserts")).StatusCode.ShouldBe(HttpStatusCode.OK);
            organiser.Html.ShouldNotContain("desert.");
            string deserts = Shown(organiser.Html);
            deserts.ShouldContain("Why each neighbourhood scored as it did");
            deserts.ShouldContain(name + ": ");
            deserts.ShouldContain("Seats within reach: left out, as the neighbourhood has no centre to travel from.");
            deserts.ShouldContain("Seats per 1,000 young people: 30 points");

            // Worked out again on request.
            (await organiser.PostAsync("/organiser/supply?band=15_17", "compute")).Headers.Location!.PathAndQuery
                .ShouldBe("/organiser/supply?band=15_17&done=computed");
            await organiser.GetAsync("/organiser/supply?band=15_17&done=computed");
            Shown(organiser.Html).ShouldContain("Supply against need has been worked out again.");

            // A provider's admin reaches neither.
            using Browser provider = db.NewBrowser();
            await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
            foreach (string path in new[] { "/organiser/supply", "/organiser/census" })
            {
                HttpResponseMessage denied = await provider.GetAsync(path);
                denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
                denied.Headers.Location!.ToString().ShouldContain("/access-denied");
            }
        }
        finally
        {
            await db.ScalarAsync<long>("with gone as (delete from platform.neighbourhood where id = @h returning 1) select count(*) from gone", ("h", hood));
        }
    }
}

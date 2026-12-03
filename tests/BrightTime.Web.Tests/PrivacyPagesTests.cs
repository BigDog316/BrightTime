using System.Net;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// The privacy notice and the parents' bill of rights (D168): anyone reads the notice, filled in
/// with the county's name, contact and where its data is kept; a county under New York's Education
/// Law 2-d also has the bill of rights, with the supplement for each district agreement in force,
/// and a county on another pack doesn't.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed class PrivacyPagesTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;
    private const string SecondOrganiser = "organiser2@kettle.example.org";

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) =>
        WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [Fact]
    public async Task Anyone_reads_the_notice_filled_in_for_the_county()
    {
        RequireDatabase();
        using Browser anyone = db.NewBrowser();
        (await anyone.GetAsync("/privacy")).StatusCode.ShouldBe(HttpStatusCode.OK);
        string page = Shown(anyone.Html);
        page.ShouldContain("Privacy notice");
        page.ShouldContain($"{KettleSeed.DisplayName} is run for {KettleSeed.RegionName}.");
        page.ShouldContain($"Write to {KettleSeed.PrivacyContactEmail}");
        page.ShouldContain("The data is kept in the United States.");
        page.ShouldContain("We never sell your data.");
        page.ShouldContain("Version " + BrightTime.Modules.Identity.Consent.PrivacyNotice.Version);
        anyone.Html.ShouldNotContain("[privacy.");
        anyone.Html.ShouldNotContain("{contact}");
        anyone.Html.ShouldContain("href=\"/privacy/student-data\"", Case.Sensitive, "Kettle is under Ed Law 2-d");
        anyone.Html.ShouldContain("href=\"/account/delete\"");
        anyone.Html.ShouldContain("href=\"/terms\"");
        anyone.Html.ShouldContain("href=\"/privacy\"", Case.Sensitive, "the footer links to it");
    }

    [Fact]
    public async Task The_bill_of_rights_lists_each_agreement_in_force_and_no_other()
    {
        RequireDatabase();
        Guid on = Guid.NewGuid();
        Guid off = Guid.NewGuid();
        await db.ScalarAsync<long>(
            """
            with made as (
            insert into integration.district_connection
                   (id, tenant_id, provider, display_name, is_enabled, dpa_reference, dpa_signed_on, dpa_expires_on, data_elements, purpose,
                    privacy_contact_name, privacy_contact_email, created_by, updated_by, enabled_by, enabled_at)
            select x.id, a.tenant_id, x.provider, x.name, x.enabled, 'DPA-2026-07', date '2026-07-01', date '2099-06-30',
                   array['grade','school'], 'Shows each student''s grade and school to the programs their family applies to.',
                   'Pat Reyes', 'privacy@kcsd.example.org', a.id, a.id,
                   case when x.enabled then b.id end, case when x.enabled then now() end
              from identity.app_user a
              join identity.app_user b on b.normalized_email = upper(@b)
             cross join (values (@on, 'classlink', 'Kettle Rights Test District', true),
                                (@off, 'clever', 'Kettle Rights Switched Off', false)) as x(id, provider, name, enabled)
             where a.normalized_email = upper(@a)
            returning 1)
            select count(*) from made
            """, ("on", on), ("off", off), ("a", Organiser), ("b", SecondOrganiser));
        try
        {
            using Browser anyone = db.NewBrowser();
            (await anyone.GetAsync("/privacy/student-data")).StatusCode.ShouldBe(HttpStatusCode.OK);
            string page = Shown(anyone.Html);
            page.ShouldContain("Parents' bill of rights for student data");
            page.ShouldContain("cannot be sold or released for any commercial purpose");
            page.ShouldContain("Kettle Rights Test District");
            page.ShouldNotContain("Kettle Rights Switched Off");
            page.ShouldNotContain("No school district shares data with BrightTime here right now.");
            page.ShouldContain("Shows each student's grade and school to the programs their family applies to.");
            page.ShouldContain("Grade, School");
            page.ShouldContain("The data is kept in the United States, in the county's own database");
            page.ShouldContain("Who else handles it");
            page.ShouldContain($"write to {KettleSeed.PrivacyContactEmail}");
            page.ShouldNotContain("DPA-2026-07", Case.Sensitive, "the supplement says what, not the agreement's own reference");
            page.ShouldNotContain("privacy@kcsd.example.org", Case.Sensitive, "the district's breach contact is for the county, not the page");
            anyone.Html.ShouldNotContain("[privacy.");
            anyone.Html.ShouldNotContain("[districts.");
            anyone.Html.ShouldNotContain("{location}");
        }
        finally
        {
            await db.ScalarAsync<long>(
                "with gone as (delete from integration.district_connection where id in (@on, @off) returning 1) select count(*) from gone",
                ("on", on), ("off", off));
        }
    }

    [Fact]
    public async Task A_county_on_another_pack_has_no_bill_of_rights()
    {
        RequireDatabase();
        await db.ScalarAsync<long>("with s as (update platform.tenant set student_privacy_pack = 'us-ferpa-baseline' where slug = @slug returning 1) select count(*) from s", ("slug", KettleSeed.TenantSlug));
        try
        {
            using Browser anyone = db.NewBrowser();
            (await anyone.GetAsync("/privacy/student-data")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await anyone.GetAsync("/privacy")).StatusCode.ShouldBe(HttpStatusCode.OK);
            anyone.Html.ShouldNotContain("href=\"/privacy/student-data\"");
        }
        finally
        {
            await db.ScalarAsync<long>("with s as (update platform.tenant set student_privacy_pack = 'ny-ed-law-2d' where slug = @slug returning 1) select count(*) from s", ("slug", KettleSeed.TenantSlug));
        }
    }

    [Fact]
    public async Task The_tenant_refuses_a_privacy_contact_that_is_not_an_address()
    {
        RequireDatabase();
        Npgsql.PostgresException refused = await Should.ThrowAsync<Npgsql.PostgresException>(() =>
            db.ScalarAsync<long>("with s as (update platform.tenant set privacy_contact_email = 'not an address' where slug = @slug returning 1) select count(*) from s", ("slug", KettleSeed.TenantSlug)));
        refused.ConstraintName.ShouldBe("ck_tenant_privacy_contact");
        Npgsql.PostgresException blank = await Should.ThrowAsync<Npgsql.PostgresException>(() =>
            db.ScalarAsync<long>("with s as (update platform.tenant set data_location = ' ' where slug = @slug returning 1) select count(*) from s", ("slug", KettleSeed.TenantSlug)));
        blank.ConstraintName.ShouldBe("ck_tenant_data_location");
    }
}

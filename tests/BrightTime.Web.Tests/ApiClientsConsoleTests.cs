using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BrightTime.Seed.Kettle;

namespace BrightTime.Web.Tests;

/// <summary>
/// Public API keys in the console (D149). The county's organiser makes a key, which is shown on
/// that page only (its hash kept, nothing in the URL), then rotates it (a new key), disables and
/// revokes it; a key with nothing to read is refused. A key may have a last day (D205), shown with
/// the days left to it. A provider's admin can't reach the page.
/// </summary>
[Collection(ConsoleDatabase.Name)]
public sealed partial class ApiClientsConsoleTests(ConsoleFixture db)
{
    private const string Organiser = KettleAccounts.OrganiserEmail;

    private void RequireDatabase() =>
        Assert.SkipUnless(db.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static string Shown(string html) => WebUtility.HtmlDecode(html).Replace("⁨", "", StringComparison.Ordinal).Replace("⁩", "", StringComparison.Ordinal);

    [GeneratedRegex(@"value=""(bt[0-9a-f]{16}\.[A-Za-z0-9_-]{43})""")]
    private static partial Regex KeyField();

    private async Task<bool> MatchesAsync(Guid id, string key) =>
        await db.ScalarAsync<bool>("select secret_hash = @h from platform.api_client where id = @id",
            ("h", SHA256.HashData(Encoding.UTF8.GetBytes(key[(key.IndexOf('.', StringComparison.Ordinal) + 1)..]))), ("id", id));

    [Fact]
    public async Task An_organiser_makes_rotates_disables_and_revokes_a_key()
    {
        RequireDatabase();
        string name = "Library finder " + Guid.NewGuid().ToString("N")[..8];
        using Browser organiser = db.NewBrowser();
        await organiser.SignInAsync(Organiser);
        (await organiser.GetAsync("/organiser/api-clients")).StatusCode.ShouldBe(HttpStatusCode.OK);
        organiser.Html.ShouldNotContain("[apiclients.");
        organiser.Html.ShouldContain("href=\"/organiser/api-clients\"");

        (await organiser.PostAsync("/organiser/api-clients", "create", ("new-name", name), ("new-rate", "60"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        Shown(organiser.Html).ShouldContain("Choose at least one thing the key can read.");

        await organiser.GetAsync("/organiser/api-clients");
        HttpResponseMessage made = await organiser.PostAsync("/organiser/api-clients", "create",
            ("new-name", name), ("new-contact", "dev@library.example.org"), ("new-scope", "listings.read"), ("new-scope", "geography.read"),
            ("new-rate", "120"), ("new-origins", "https://library.example.org\nhttps://branch.example.org"));
        made.StatusCode.ShouldBe(HttpStatusCode.OK);
        made.Headers.CacheControl!.NoStore.ShouldBeTrue();
        string key = KeyField().Match(organiser.Html).Groups[1].Value;
        key.ShouldNotBeEmpty();
        Guid id = await db.ScalarAsync<Guid>("select id from platform.api_client where name = @n", ("n", name));
        (await MatchesAsync(id, key)).ShouldBeTrue();
        (await db.ScalarAsync<string>("select array_to_string(scopes, ',') || ' ' || rate_limit_per_min || ' ' || array_to_string(allowed_origins, ',') from platform.api_client where id = @id",
            ("id", id))).ShouldBe("listings.read,geography.read 120 https://library.example.org,https://branch.example.org");

        // Shown once: the page again has the client, not its key.
        await organiser.GetAsync("/organiser/api-clients");
        string page = Shown(organiser.Html);
        page.ShouldContain(name);
        page.ShouldContain(key[..key.IndexOf('.', StringComparison.Ordinal)]);
        page.ShouldNotContain(key);
        page.ShouldContain("Programs, Neighbourhoods and places");

        await organiser.PostAsync("/organiser/api-clients", "rotate-" + id);
        string fresh = KeyField().Match(organiser.Html).Groups[1].Value;
        fresh.ShouldNotBeEmpty();
        fresh.ShouldNotBe(key);
        (await MatchesAsync(id, fresh)).ShouldBeTrue();

        await organiser.GetAsync("/organiser/api-clients");
        (await organiser.PostAsync("/organiser/api-clients", "enable-" + id)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/api-clients?done=disabled");
        (await db.ScalarAsync<bool>("select is_enabled from platform.api_client where id = @id", ("id", id))).ShouldBeFalse();
        await organiser.GetAsync("/organiser/api-clients");
        (await organiser.PostAsync("/organiser/api-clients", "revoke-" + id)).Headers.Location!.PathAndQuery.ShouldBe("/organiser/api-clients?done=revoked");
        (await db.ScalarAsync<bool>("select revoked_at is not null and secret_hash is null from platform.api_client where id = @id", ("id", id))).ShouldBeTrue();
        await organiser.GetAsync("/organiser/api-clients?done=revoked");
        Shown(organiser.Html).ShouldContain("Revoked: its key stops within a minute, for good.");

        // A last day (D205): today or later, shown with the days left; one already gone is refused.
        string last = await db.ScalarAsync<string>("select to_char((now() at time zone timezone)::date + 9, 'YYYY-MM-DD') from platform.tenant where id = (select tenant_id from platform.api_client where id = @id)", ("id", id));
        string gone = await db.ScalarAsync<string>("select to_char((now() at time zone timezone)::date - 1, 'YYYY-MM-DD') from platform.tenant where id = (select tenant_id from platform.api_client where id = @id)", ("id", id));
        string dated = "Museum guide " + Guid.NewGuid().ToString("N")[..8];
        await organiser.GetAsync("/organiser/api-clients");
        await organiser.PostAsync("/organiser/api-clients", "create", ("new-name", dated), ("new-scope", "listings.read"), ("new-rate", "60"), ("new-expires", gone));
        Shown(organiser.Html).ShouldContain("A key's last day is today or later, and at most 3 years away.");
        await organiser.GetAsync("/organiser/api-clients");
        await organiser.PostAsync("/organiser/api-clients", "create", ("new-name", dated), ("new-scope", "listings.read"), ("new-rate", "60"), ("new-expires", last));
        (await db.ScalarAsync<string>("select to_char(expires_on, 'YYYY-MM-DD') from platform.api_client where name = @n", ("n", dated))).ShouldBe(last);
        await organiser.GetAsync("/organiser/api-clients");
        Shown(organiser.Html).ShouldContain("9 days left");
        organiser.Html.ShouldContain($"value=\"{last}\"");

        using Browser provider = db.NewBrowser();
        await provider.SignInAsync($"admin@{db.Data.Organisations.First(o => o.Status == "approved").Slug}.example.org");
        HttpResponseMessage denied = await provider.GetAsync("/organiser/api-clients");
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location!.ToString().ShouldContain("/access-denied");
    }
}

using System.Globalization;
using BrightTime.Abstractions.Messaging;
using BrightTime.Hosting.Tenancy;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Provision;
using BrightTime.Seed.Kettle;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// D172: a new tenant from a tenant file: written whole or not at all, opened only when it's
/// ready, and its first organisers sent a link to choose a password.
/// </summary>
/// <remarks>
/// The tests share <c>brighttime_provision</c>, built from <c>db/schema</c> at the start of a run
/// and left behind to inspect. Each test's tenant has a slug and hosts of its own.
/// </remarks>
[Collection(nameof(DatabaseCollection))]
public sealed partial class ProvisionTests(DatabaseFixture database)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _built;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_file_makes_a_whole_tenant_that_waits_to_open()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());

        ProvisionedTenant made = await new TenantProvisioner(source).CreateAsync(TenantFile.Parse(County("whole")), Ct);
        Guid t = made.Id.Value;

        made.SchoolsWithoutNeighbourhood.ShouldBe(["Far Away School"]);
        (await Scalar<string>(source, "select status from platform.tenant where id = $1", t)).ShouldBe("provisioning");
        (await Scalar<string>(source, "select distance_unit from platform.tenant where id = $1", t)).ShouldBe("mi", "miles unless the file says km (D185)");
        (await Scalar<string>(source, "select string_agg(host || ':' || is_primary, ',' order by host) from platform.tenant_domain where tenant_id = $1", t))
            .ShouldBe("whole.example.org:true,www.whole.example.org:false");
        (await Scalar<string>(source, "select string_agg(locale || ':' || is_default || ':' || ts_config, ',' order by sort_order) from platform.tenant_locale where tenant_id = $1", t))
            .ShouldBe("en:true:platform.ts_en,es:false:platform.ts_es");

        // The county and the town are the union of the two neighbourhoods, which share an edge.
        double a = await Scalar<double>(source, "select st_area(boundary) from platform.neighbourhood where tenant_id = $1 and code = 'north-a'", t);
        double b = await Scalar<double>(source, "select st_area(boundary) from platform.neighbourhood where tenant_id = $1 and code = 'north-b'", t);
        foreach (string code in new[] { "whole-county", "north-town" })
        {
            double union = await Scalar<double>(source, $"select st_area(boundary) from platform.neighbourhood where tenant_id = $1 and code = '{code}'", t);
            union.ShouldBe(a + b, (a + b) * 1e-6, code);
        }

        (await Scalar<long>(source, "select count(*) from platform.neighbourhood where tenant_id = $1 and boundary is not null and (centroid is null or land_area_sqkm is null)", t)).ShouldBe(0L);
        (await Scalar<bool>(source, "select boundary is null from platform.neighbourhood where tenant_id = $1 and code = 'far'", t)).ShouldBeTrue("A place with no boundary and no children with one has none.");
        (await Scalar<string>(source, "select string_agg(locale || '=' || name, ',' order by locale) from platform.neighbourhood_name nn join platform.neighbourhood n on n.id = nn.neighbourhood_id where n.tenant_id = $1 and n.code = 'north-a'", t))
            .ShouldBe("en=North A,es=Norte A");
        (await Scalar<bool>(source, "select st_equals(d.boundary::geometry, n.boundary::geometry) from platform.school_district d, platform.neighbourhood n where d.tenant_id = $1 and n.tenant_id = $1 and n.code = 'north-town'", t))
            .ShouldBeTrue();
        (await Scalar<string>(source, "select n.code || '/' || d.name || '/' || s.grade_min || '-' || s.grade_max from platform.school s join platform.neighbourhood n on n.id = s.neighbourhood_id join platform.school_district d on d.id = s.district_id where s.tenant_id = $1 and s.name = 'North Elementary'", t))
            .ShouldBe("north-a/North Central SD/-1-5");
        (await Scalar<string>(source, "select n.code from platform.school s join platform.neighbourhood n on n.id = s.neighbourhood_id where s.tenant_id = $1 and s.name = 'Named School'", t))
            .ShouldBe("north-b");

        // The standard taxonomy, with ids of its own and names only in the tenant's languages.
        (await Scalar<long>(source, "select count(*) from platform.taxonomy_term where tenant_id = $1", t)).ShouldBe(KettleTaxonomy.Terms().Count);
        (await Scalar<long>(source, "select count(*) from platform.taxonomy_term where tenant_id = $1 and id = any($2)", t,
            KettleTaxonomy.Terms().Select(x => x.Id).ToArray())).ShouldBe(0L);
        (await Scalar<string>(source, "select string_agg(distinct locale, ',' order by locale) from platform.taxonomy_term_name nm join platform.taxonomy_term x on x.id = nm.term_id where x.tenant_id = $1", t))
            .ShouldBe("en,es");
        (await Scalar<long>(source, "select count(*) from platform.taxonomy_term c join platform.taxonomy_term p on p.id = c.parent_id where c.tenant_id = $1 and p.tenant_id <> $1", t))
            .ShouldBe(0L);

        // Every standard role with its permissions, and the organisers: no password yet.
        (await Scalar<long>(source, "select count(*) from identity.app_role where tenant_id = $1", t)).ShouldBe(BrightTimeRoles.DefaultPermissions.Count);
        (await Scalar<long>(source, "select count(*) from identity.app_role_claim c join identity.app_role r on r.id = c.role_id where r.tenant_id = $1", t))
            .ShouldBe(BrightTimeRoles.DefaultPermissions.Sum(r => r.Value.Count));
        (await Scalar<string>(source,
            """
            select string_agg(u.email || ':' || r.name || ':' || (u.password_hash is null) || ':' || u.email_confirmed, ',' order by u.email)
              from identity.app_user u join identity.app_user_role ur on ur.user_id = u.id join identity.app_role r on r.id = ur.role_id
             where u.tenant_id = $1
            """, t)).ShouldBe("ana@whole.example.org:network_organiser:true:false,ben@whole.example.org:network_organiser:true:false");

        (await Scalar<string>(source, "select action || ':' || subject_ids[1] from platform.audit_event where tenant_id = $1", t))
            .ShouldBe($"{TenantProvisioner.ProvisionedAction}:{t}");
    }

    [Fact]
    public async Task A_slug_or_host_in_use_is_refused_and_nothing_is_written()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());
        TenantProvisioner provisioner = new(source);
        await provisioner.CreateAsync(TenantFile.Parse(County("taken")), Ct);

        ProvisionRefusedException again = await Should.ThrowAsync<ProvisionRefusedException>(() =>
            provisioner.CreateAsync(TenantFile.Parse(County("taken", host: "other.example.org")), Ct));
        again.Problems.ShouldContain(p => p.Contains("slug \"taken\" is already a tenant's", StringComparison.Ordinal));

        ProvisionRefusedException host = await Should.ThrowAsync<ProvisionRefusedException>(() =>
            provisioner.CreateAsync(TenantFile.Parse(County("untaken", host: "taken.example.org")), Ct));
        host.Problems.ShouldBe(["domains: \"taken.example.org\" is already another tenant's.", "domains: \"www.taken.example.org\" is already another tenant's."]);

        (await Scalar<long>(source, "select count(*) from platform.tenant where slug in ('untaken')")).ShouldBe(0L);
        (await Scalar<long>(source, "select count(*) from identity.app_user where email = 'ana@untaken.example.org'")).ShouldBe(0L);
    }

    [Fact]
    public void Every_problem_in_a_file_is_listed_at_once()
    {
        TenantFile file = TenantFile.Parse(
            """
            {
              "slug": "Bad Slug",
              "displayName": "",
              "regionName": "Somewhere",
              "regionKind": "planet",
              "timezone": "Mars/Olympus",
              "defaultLocale": "fr",
              "locales": ["en", "en", "xx"],
              "studentPrivacyPack": "none",
              "minCellSize": 3,
              "distanceUnit": "furlongs",
              "domains": ["Has Spaces.example.org"],
              "areas": [
                { "code": "a", "kind": "neighbourhood", "parent": "b", "name": { "en": "A" } },
                { "code": "b", "kind": "town", "parent": "a", "name": { "es": "B" }, "boundary": { "type": "Point", "coordinates": [0, 0] } }
              ],
              "districts": [ { "name": "D", "areas": ["nowhere"] } ],
              "schools": [ { "name": "S", "district": "Q", "gradeMin": 5, "gradeMax": 2, "location": [200, 0] } ],
              "organisers": ["only@example.org", "ONLY@example.org", "not-an-address"]
            }
            """);

        IReadOnlyList<string> problems = TenantFileRules.Problems(file);

        string[] expected =
        [
            "slug \"Bad Slug\"",
            "displayName:",
            "regionKind \"planet\"",
            "timezone \"Mars/Olympus\"",
            "locales: \"xx\" isn't offered",
            "locales: \"en\" is listed twice",
            "defaultLocale \"fr\"",
            "studentPrivacyPack \"none\"",
            "minCellSize:",
            "distanceUnit \"furlongs\"",
            "privacyContactEmail",
            "dataLocation:",
            "domains: \"Has Spaces.example.org\"",
            "areas[\"b\"]: kind \"town\"",
            "areas[\"b\"]: needs a name in the default language",
            "areas[\"b\"]: boundary is a GeoJSON Polygon or MultiPolygon",
            "areas[\"a\"]: its parents go round in a loop",
            "areas: at least one neighbourhood with a boundary",
            "districts[\"D\"]: area \"nowhere\"",
            "schools[\"S\"]: district \"Q\"",
            "schools[\"S\"]: grades",
            "schools[\"S\"]: location",
            "organisers: at least two different people",
            "organisers: \"not-an-address\"",
        ];
        foreach (string start in expected)
        {
            problems.ShouldContain(p => p.StartsWith(start, StringComparison.Ordinal), $"Expected a problem starting {start}. Got:\n{string.Join("\n", problems)}");
        }
    }

    [Fact]
    public void The_example_tenant_file_is_a_valid_one()
    {
        string path = Path.Combine(DatabaseFixture.RepositoryRoot, "deploy", "tenant-file.example.json");

        TenantFileRules.Problems(TenantFile.Parse(File.ReadAllText(path))).ShouldBeEmpty();
    }

    [Fact]
    public void A_property_the_format_does_not_have_is_refused()
    {
        ProvisionRefusedException refused = Should.Throw<ProvisionRefusedException>(() => TenantFile.Parse("""{ "slug": "x", "timeZone2": "UTC" }"""));
        refused.Problems.ShouldHaveSingleItem().ShouldContain("timeZone2");
    }

    [Fact]
    public async Task A_boundary_PostGIS_finds_invalid_is_refused_before_anything_is_written()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());

        // A bow tie crosses itself; latitude first puts a point at longitude 42, latitude -200;
        // and a polygon whose coordinates aren't numbers isn't GeoJSON at all.
        string file = County("shapes")
            .Replace(Box(-75.0, 42.0, -74.9, 42.1), """{ "type": "Polygon", "coordinates": [[[0,0],[1,1],[1,0],[0,1],[0,0]]] }""", StringComparison.Ordinal)
            .Replace(Box(-74.9, 42.0, -74.8, 42.1), """{ "type": "Polygon", "coordinates": [[[42,-200],[42.1,-200],[42.1,-199],[42,-200]]] }""", StringComparison.Ordinal)
            .Replace("\"name\": { \"en\": \"Far\" }", "\"name\": { \"en\": \"Far\" }, \"boundary\": { \"type\": \"Polygon\", \"coordinates\": \"none\" }", StringComparison.Ordinal);

        ProvisionRefusedException refused = await Should.ThrowAsync<ProvisionRefusedException>(() =>
            new TenantProvisioner(source).CreateAsync(TenantFile.Parse(file), Ct));

        refused.Problems.ShouldContain(p => p.StartsWith("areas[\"north-a\"]: boundary isn't a valid shape: Self-intersection", StringComparison.Ordinal));
        refused.Problems.ShouldContain(p => p.StartsWith("areas[\"north-b\"]: boundary has coordinates outside", StringComparison.Ordinal));
        refused.Problems.ShouldContain(p => p.StartsWith("areas[\"far\"]: boundary isn't GeoJSON PostGIS can read", StringComparison.Ordinal));
        (await Scalar<long>(source, "select count(*) from platform.tenant where slug = 'shapes'")).ShouldBe(0L);
    }

    [Fact]
    public async Task A_tenant_opens_only_when_ready_and_only_once()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());
        ProvisionedTenant made = await new TenantProvisioner(source).CreateAsync(TenantFile.Parse(County("ready")), Ct);
        TenantActivation activation = new(source);

        // One organiser deactivated: one isn't enough.
        await Exec(source, "update identity.app_user set status = 'deactivated' where tenant_id = $1 and email = 'ben@ready.example.org'", made.Id.Value);
        ProvisionRefusedException early = await Should.ThrowAsync<ProvisionRefusedException>(() => activation.ActivateAsync("ready", Ct));
        early.Problems.ShouldBe(["1 active network organiser(s); at least 2, since several things need a second person."]);
        (await Scalar<string>(source, "select status from platform.tenant where id = $1", made.Id.Value)).ShouldBe("provisioning");

        await Exec(source, "update identity.app_user set status = 'active' where tenant_id = $1", made.Id.Value);
        (await activation.MissingAsync("ready", Ct)).ShouldBeEmpty();
        ProvisionTenant opened = await activation.ActivateAsync("ready", Ct);

        opened.Status.ShouldBe("active");
        (await Scalar<string>(source, "select status from platform.tenant where id = $1", made.Id.Value)).ShouldBe("active");
        (await Scalar<long>(source, "select count(*) from platform.audit_event where tenant_id = $1 and action = $2", made.Id.Value, TenantActivation.ActivatedAction))
            .ShouldBe(1L);
        (await Should.ThrowAsync<ProvisionRefusedException>(() => activation.ActivateAsync("ready", Ct)))
            .Problems.ShouldBe(["The tenant is active; only a tenant being provisioned is activated here."]);
        (await Should.ThrowAsync<ProvisionRefusedException>(() => activation.ActivateAsync("nobody", Ct)))
            .Problems.ShouldBe(["There's no tenant \"nobody\"."]);
    }

    [Fact]
    public async Task Each_organiser_is_sent_a_link_that_sets_their_password_and_lasts_three_days()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());
        ProvisionedTenant made = await new TenantProvisioner(source).CreateAsync(TenantFile.Parse(County("invited")), Ct);
        FixedClock clock = new(DateTimeOffset.UtcNow);
        PasswordAccounts accounts = new(source, clock);
        RecordingMail mail = new();
        OrganiserInvitations invitations = new(source, accounts, mail, new TenancyOptions { PublicScheme = "https", PublicPort = 8443 }, null, NullLoggerFactory.Instance);

        // Not before the site is open: the link would land on a 503.
        (await Should.ThrowAsync<ProvisionRefusedException>(() => invitations.SendAsync("invited", Ct)))
            .Problems.ShouldHaveSingleItem().ShouldContain("activate it first");
        await new TenantActivation(source).ActivateAsync("invited", Ct);

        IReadOnlyList<InvitationOutcome> first = await invitations.SendAsync("invited", Ct);

        first.Select(o => (o.Email, o.Sent)).ShouldBe([("ana@invited.example.org", true), ("ben@invited.example.org", true)]);
        mail.Sent.Select(m => m.To).ShouldBe(["ana@invited.example.org", "ben@invited.example.org"]);
        EmailMessage ana = mail.Sent[0];
        ana.Subject.ShouldBe("Your organiser account for Invited County Youth Programs");
        ana.Locale.Code.ShouldBe("en");
        ana.TextBody.ShouldContain("within 3 days");
        string link = ana.TextBody.Split("\n\n")[2];
        link.ShouldStartWith("https://invited.example.org:8443/account/reset?token=");
        ana.HtmlBody.ShouldContain("Choose a password");

        // The reset link lasts the invitation's three days, and sets the password and confirms the address.
        string stored = await Scalar<string>(source, "select t.value from identity.app_user_token t join identity.app_user u on u.id = t.user_id where u.email = 'ana@invited.example.org'");
        long expires = long.Parse(stored.Split('|')[1], CultureInfo.InvariantCulture);
        DateTimeOffset.FromUnixTimeSeconds(expires).ShouldBe(clock.UtcNow + PasswordAccounts.InvitationLifetime, TimeSpan.FromSeconds(1));
        string token = Uri.UnescapeDataString(link[(link.IndexOf("token=", StringComparison.Ordinal) + 6)..]);
        clock.Advance(TimeSpan.FromDays(2));
        (await accounts.ResetAsync(made.Id, token, "A-new-passphrase-" + Guid.NewGuid().ToString("N")[..8], Ct)).IsSuccess.ShouldBeTrue();
        (await Scalar<bool>(source, "select password_hash is not null and email_confirmed from identity.app_user where email = 'ana@invited.example.org'"))
            .ShouldBeTrue();

        (await Scalar<long>(source, "select count(*) from platform.audit_event where tenant_id = $1 and action = $2 and detail->>'email_sent' = 'true'",
            made.Id.Value, OrganiserInvitations.InvitedAction)).ShouldBe(2L);

        // Again: nothing for Ana, who has a password; a fresh link for Ben, the first one replaced.
        IReadOnlyList<InvitationOutcome> again = await invitations.SendAsync("invited", Ct);
        again.Select(o => (o.Email, o.Sent)).ShouldBe([("ben@invited.example.org", true)]);
        mail.Sent.Count.ShouldBe(3);

        // And within the resend interval, nothing, said so.
        IReadOnlyList<InvitationOutcome> soon = await invitations.SendAsync("invited", Ct);
        soon.ShouldHaveSingleItem().Note.ShouldBe("not sent: one went less than a minute ago");
        mail.Sent.Count.ShouldBe(3);
    }

    [Fact]
    public async Task An_invitation_is_in_the_tenants_language_and_a_refused_send_is_said()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());
        string file = County("arabic").Replace("\"defaultLocale\": \"en\"", "\"defaultLocale\": \"ar\"", StringComparison.Ordinal)
            .Replace("\"locales\": [\"en\", \"es\"]", "\"locales\": [\"ar\", \"en\", \"es\"]", StringComparison.Ordinal)
            .Replace("\"en\": \"North A\"", "\"ar\": \"الشمال أ\", \"en\": \"North A\"", StringComparison.Ordinal)
            .Replace("\"en\": \"North B\"", "\"ar\": \"الشمال ب\"", StringComparison.Ordinal)
            .Replace("\"en\": \"North Town\"", "\"ar\": \"البلدة\"", StringComparison.Ordinal)
            .Replace("\"en\": \"Arabic County\"", "\"ar\": \"المقاطعة\"", StringComparison.Ordinal)
            .Replace("\"en\": \"Far\"", "\"ar\": \"بعيد\"", StringComparison.Ordinal);
        await new TenantProvisioner(source).CreateAsync(TenantFile.Parse(file), Ct);
        await new TenantActivation(source).ActivateAsync("arabic", Ct);
        RecordingMail mail = new() { Refuse = true };

        IReadOnlyList<InvitationOutcome> outcomes = await new OrganiserInvitations(
            source, new PasswordAccounts(source, new SystemClock()), mail, new TenancyOptions(), new Uri("https://single.example.org/"), NullLoggerFactory.Instance)
            .SendAsync("arabic", Ct);

        outcomes.ShouldAllBe(o => !o.Sent && o.Note == "refused by the mail server: rejected");
        EmailMessage message = mail.Sent[0];
        message.Locale.Code.ShouldBe("ar");
        message.HtmlBody.ShouldStartWith("<div lang=\"ar\" dir=\"rtl\">");
        message.TextBody.ShouldContain("https://single.example.org/account/reset?token=");
        (await Scalar<long>(source, "select count(*) from platform.audit_event a join platform.tenant t on t.id = a.tenant_id where t.slug = 'arabic' and a.action = $1 and a.detail->>'email_sent' = 'false'",
            OrganiserInvitations.InvitedAction)).ShouldBe(2L);
    }

    [Fact]
    public async Task A_role_that_obeys_row_level_security_is_refused()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string app = new NpgsqlConnectionStringBuilder(await BuildAsync()) { Options = "-c role=brighttime_app" }.ConnectionString;
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(app);

        (await Should.ThrowAsync<ProvisionRefusedException>(() => new TenantProvisioner(source).CheckAsync(TenantFile.Parse(County("rls")), Ct)))
            .Problems.ShouldHaveSingleItem().ShouldContain("bypass row-level security");
    }

    /// <summary>A small county: a town of two neighbourhoods that share an edge, a far place, two districts' worth of schools.</summary>
    private static string County(string slug, string? host = null) =>
        $$"""
        {
          // Comments and trailing commas are allowed.
          "slug": "{{slug}}",
          "displayName": "{{Title(slug)}} County Youth Programs",
          "regionName": "{{Title(slug)}} County, New York",
          "timezone": "America/New_York",
          "defaultLocale": "en",
          "locales": ["en", "es"],
          "studentPrivacyPack": "ny-ed-law-2d",
          "privacyContactEmail": "privacy@{{slug}}.example.org",
          "dataLocation": "the United States",
          "domains": ["{{host ?? slug + ".example.org"}}", "www.{{host ?? slug + ".example.org"}}"],
          "areas": [
            { "code": "{{slug}}-county", "kind": "county", "name": { "en": "{{Title(slug)}} County" } },
            { "code": "north-town", "kind": "municipality", "parent": "{{slug}}-county", "name": { "en": "North Town" } },
            { "code": "north-a", "kind": "neighbourhood", "parent": "north-town", "name": { "en": "North A", "es": "Norte A" },
              "boundary": {{Box(-75.0, 42.0, -74.9, 42.1)}} },
            { "code": "north-b", "kind": "neighbourhood", "parent": "north-town", "name": { "en": "North B" },
              "boundary": {{Box(-74.9, 42.0, -74.8, 42.1)}} },
            { "code": "far", "kind": "custom", "parent": "{{slug}}-county", "name": { "en": "Far" } },
          ],
          "districts": [ { "name": "North Central SD", "ncesId": "3600001", "areas": ["north-town"] } ],
          "schools": [
            { "name": "North Elementary", "district": "North Central SD", "gradeMin": -1, "gradeMax": 5, "location": [-74.95, 42.05] },
            { "name": "Named School", "area": "north-b", "location": [-74.95, 42.05] },
            { "name": "Far Away School", "location": [-70.0, 40.0] },
          ],
          "organisers": ["ben@{{slug}}.example.org", "ana@{{slug}}.example.org"],
        }
        """;

    private static string Box(double west, double south, double east, double north) =>
        string.Create(CultureInfo.InvariantCulture,
            $$"""{ "type": "Polygon", "coordinates": [[[{{west}},{{south}}],[{{east}},{{south}}],[{{east}},{{north}}],[{{west}},{{north}}],[{{west}},{{south}}]]] }""");

    private static string Title(string slug) => char.ToUpperInvariant(slug[0]) + slug[1..];

    private async Task<string> BuildAsync()
    {
        await Gate.WaitAsync(Ct);
        try
        {
            if (_built is { } built)
            {
                return built;
            }

            await using (NpgsqlConnection admin = await Sql.OpenAsync(database.ConnectionString, Ct))
            {
                await Sql.ExecAsync(admin, null, "drop database if exists brighttime_provision with (force)", []);
                await Sql.ExecAsync(admin, null, "create database brighttime_provision", []);
            }

            string connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Database = "brighttime_provision" }.ConnectionString;
            await using (NpgsqlConnection open = await Sql.OpenAsync(connection, Ct))
            {
                string schema = Path.Combine(DatabaseFixture.RepositoryRoot, "db", "schema");
                foreach (string file in Directory.GetFiles(schema, "*.sql").Order(StringComparer.Ordinal))
                {
                    await Sql.ExecAsync(open, null, await File.ReadAllTextAsync(file, Ct), []);
                }
            }

            return _built = connection;
        }
        finally
        {
            Gate.Release();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test literals.")]
    private static async Task<T> Scalar<T>(NpgsqlDataSource source, string sql, params object[] values)
    {
        await using NpgsqlCommand command = source.CreateCommand(sql);
        foreach (object value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        object? result = await command.ExecuteScalarAsync(Ct);
        return result is T typed ? typed : (T)Convert.ChangeType(result!, typeof(T), CultureInfo.InvariantCulture);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test literals.")]
    private static async Task Exec(NpgsqlDataSource source, string sql, params object[] values)
    {
        await using NpgsqlCommand command = source.CreateCommand(sql);
        foreach (object value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed class RecordingMail : IEmailSender
    {
        public bool Refuse { get; init; }

        public List<EmailMessage> Sent { get; } = [];

        public Task<DeliveryReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            lock (Sent)
            {
                Sent.Add(message);
            }

            return Task.FromResult(Refuse ? new DeliveryReceipt(false, null, "rejected") : new DeliveryReceipt(true, "test"));
        }
    }
}

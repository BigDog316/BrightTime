using System.Text.Json;
using System.Text.Json.Nodes;
using BrightTime.Provision;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// D174: an existing tenant kept in line with its file. <c>plan</c> lists exactly what
/// <c>update</c> writes; something left out goes if nothing refers to it, and is retired if
/// something does; a district still referred to, a time zone once open, and another tenant's host
/// are refused, with nothing written.
/// </summary>
public sealed partial class ProvisionTests
{
    [Fact]
    public async Task A_plan_lists_exactly_what_the_update_writes_and_an_unchanged_file_changes_nothing()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());
        TenantUpdater updater = new(source);
        Guid t = (await new TenantProvisioner(source).CreateAsync(TenantFile.Parse(County("upd")), Ct)).Id.Value;

        TenantUpdate same = await updater.UpdateAsync(TenantFile.Parse(County("upd")), write: true, Ct);
        same.Changes.ShouldBeEmpty("the file it was made from changes nothing");
        same.Written.ShouldBeFalse();

        TenantFile changed = Edited("upd", f =>
        {
            f["displayName"] = "Upd County Youth and Family Programs";
            f["distanceUnit"] = "km";
            f["domains"] = new JsonArray("new.upd.example.org", "upd.example.org");
            f["locales"] = new JsonArray("en", "es", "bn");
            JsonObject b = Item(f, "areas", "code", "north-b");
            b["name"]!["es"] = "Norte B";
            b["boundary"] = JsonNode.Parse(Box(-74.9, 42.0, -74.85, 42.1));
            f["areas"]!.AsArray().Add(JsonNode.Parse(
                $$"""{ "code": "north-c", "kind": "neighbourhood", "parent": "north-town", "name": { "en": "North C" }, "boundary": {{Box(-74.8, 42.0, -74.7, 42.1)}} }"""));
            Item(f, "districts", "name", "North Central SD")["name"] = "North Central School District";
            JsonObject elementary = Item(f, "schools", "name", "North Elementary");
            elementary["district"] = "North Central School District";
            elementary["gradeMin"] = 0;
            Item(f, "schools", "name", "Named School")["area"] = "north-c";
        });

        TenantUpdate planned = await updater.UpdateAsync(changed, write: false, Ct);
        planned.Written.ShouldBeFalse();
        (await Scalar<string>(source, "select display_name from platform.tenant where id = $1", t)).ShouldBe("Upd County Youth Programs", "a plan writes nothing");
        planned.Changes.ShouldBe(
        [
            "displayName is now \"Upd County Youth and Family Programs\" (was \"Upd County Youth Programs\").",
            "distanceUnit is now \"km\" (was \"mi\").",
            "domains: \"new.upd.example.org\" added.",
            "domains: \"www.upd.example.org\" removed.",
            "domains: the primary is now \"new.upd.example.org\" (was \"upd.example.org\").",
            "locales: \"bn\" added.",
            "areas[\"north-b\"]: name in es \"Norte B\" added.",
            "areas[\"north-b\"]: boundary changed.",
            "areas[\"north-c\"]: added.",
            "areas[\"north-town\"]: boundary changed.",
            "areas[\"upd-county\"]: boundary changed.",
            "districts[\"North Central School District\"]: name is now \"North Central School District\" (was \"North Central SD\").",
            "districts[\"North Central School District\"]: boundary changed.",
            "schools[\"North Elementary\"]: district is now \"North Central School District\" (was \"North Central SD\").",
            "schools[\"North Elementary\"]: grades is now \"0 to 5\" (was \"-1 to 5\").",
            "schools[\"Named School\"]: neighbourhood is now \"north-c\" (was \"north-b\").",
        ], ignoreOrder: true);
        planned.Notes.ShouldContain(n => n.StartsWith("locales: the standard taxonomy's names in \"bn\" were added to", StringComparison.Ordinal));

        TenantUpdate written = await updater.UpdateAsync(changed, write: true, Ct);
        written.Written.ShouldBeTrue();
        written.Changes.ShouldBe(planned.Changes);
        (await new BrightTime.Modules.Platform.Tenancy.SqlTenantLookup(source).FindByIdAsync(new BrightTime.SharedKernel.Ids.TenantId(t), Ct))
            .ShouldNotBeNull().DistanceUnit.ShouldBe(BrightTime.SharedKernel.Geo.DistanceUnit.Kilometres, "each request's tenant reads the unit the file set (D185)");
        (await Scalar<string>(source, "select string_agg(host || ':' || is_primary, ',' order by host) from platform.tenant_domain where tenant_id = $1", t))
            .ShouldBe("new.upd.example.org:true,upd.example.org:false");
        (await Scalar<string>(source, "select string_agg(locale || ':' || is_default, ',' order by sort_order) from platform.tenant_locale where tenant_id = $1", t))
            .ShouldBe("en:true,es:false,bn:false");
        (await Scalar<long>(source, "select count(*) from platform.taxonomy_term_name nm join platform.taxonomy_term x on x.id = nm.term_id where x.tenant_id = $1 and nm.locale = 'bn'", t))
            .ShouldBeGreaterThan(0L);
        (await Scalar<long>(source, "select count(*) from platform.school_district where tenant_id = $1", t)).ShouldBe(1L, "renamed, by its NCES id, not made again");
        double town = await Scalar<double>(source, "select st_area(boundary) from platform.neighbourhood where tenant_id = $1 and code = 'north-town'", t);
        double parts = await Scalar<double>(source, "select sum(st_area(boundary)) from platform.neighbourhood where tenant_id = $1 and code in ('north-a', 'north-b', 'north-c')", t);
        town.ShouldBe(parts, parts * 1e-6);
        (await Scalar<string>(source, "select action from platform.audit_event where tenant_id = $1 and action = $2", t, TenantUpdater.UpdatedAction)).ShouldNotBeNull();

        (await updater.UpdateAsync(changed, write: true, Ct)).Changes.ShouldBeEmpty("run again, there's nothing left to do");
        (await Scalar<long>(source, "select count(*) from platform.audit_event where tenant_id = $1 and action = $2", t, TenantUpdater.UpdatedAction)).ShouldBe(1L);
    }

    [Fact]
    public async Task Something_left_out_is_removed_if_nothing_refers_to_it_and_retired_if_something_does()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());
        TenantUpdater updater = new(source);
        Guid t = (await new TenantProvisioner(source).CreateAsync(TenantFile.Parse(County("retire")), Ct)).Id.Value;

        // Someone lives in North A and goes to North Elementary.
        await Exec(source,
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind, status, neighbourhood_id, home_school_id)
            select gen_random_uuid(), $1, 'kid@retire.example.org', 'KID@RETIRE.EXAMPLE.ORG', 'kid@retire.example.org', 'KID@RETIRE.EXAMPLE.ORG', true,
                   'stamp', 'stamp', 'adult', 'active',
                   (select id from platform.neighbourhood where tenant_id = $1 and code = 'north-a'),
                   (select id from platform.school where tenant_id = $1 and name = 'North Elementary')
            """, t);

        // North A, Far, North Elementary and Named School left out; the district covers North B.
        TenantFile smaller = Edited("retire", f =>
        {
            Drop(f, "areas", "code", "north-a");
            Drop(f, "areas", "code", "far");
            Drop(f, "schools", "name", "North Elementary");
            Drop(f, "schools", "name", "Named School");
            Item(f, "districts", "name", "North Central SD")["areas"] = new JsonArray("north-b");
        });

        TenantUpdate update = await updater.UpdateAsync(smaller, write: true, Ct);
        update.Changes.ShouldContain("areas[\"north-a\"]: retired.");
        update.Changes.ShouldContain("areas[\"far\"]: removed.");
        update.Changes.ShouldContain("schools[\"North Elementary\"]: retired.");
        update.Changes.ShouldContain("schools[\"Named School\"]: removed.");
        update.Notes.ShouldContain("areas[\"north-a\"]: retired, not removed: 1 in identity.app_user, 1 in platform.school refer to it.");
        update.Notes.ShouldContain("schools[\"North Elementary\"]: retired, not removed: 1 in identity.app_user refer to it.");
        (await Scalar<bool>(source, "select effective_to < current_date from platform.neighbourhood where tenant_id = $1 and code = 'north-a'", t)).ShouldBeTrue();
        (await Scalar<bool>(source, "select is_active from platform.school where tenant_id = $1 and name = 'North Elementary'", t)).ShouldBeFalse();
        (await Scalar<long>(source, "select count(*) from platform.neighbourhood where tenant_id = $1 and code = 'far'", t)).ShouldBe(0L);
        (await Scalar<bool>(source,
            """
            select st_equals(town.boundary::geometry, b.boundary::geometry)
              from platform.neighbourhood town, platform.neighbourhood b
             where town.tenant_id = $1 and town.code = 'north-town' and b.tenant_id = $1 and b.code = 'north-b'
            """, t)).ShouldBeTrue("a retired place no longer counts in its parent's boundary");
        (await Scalar<long>(source, "select count(*) from identity.app_user where tenant_id = $1 and neighbourhood_id is not null and home_school_id is not null", t))
            .ShouldBe(1L, "what refers to a retired place or school still does");

        // The full file again brings them back, and adds what had gone.
        TenantUpdate back = await updater.UpdateAsync(TenantFile.Parse(County("retire")), write: true, Ct);
        back.Changes.ShouldContain("areas[\"north-a\"]: brought back.");
        back.Changes.ShouldContain("schools[\"North Elementary\"]: brought back.");
        back.Changes.ShouldContain("areas[\"far\"]: added.");
        back.Changes.ShouldContain("schools[\"Named School\"]: added.");
    }

    [Fact]
    public async Task A_district_still_referred_to_a_time_zone_once_open_and_another_tenants_host_are_refused()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(await BuildAsync());
        TenantUpdater updater = new(source);
        TenantProvisioner provisioner = new(source);
        Guid t = (await provisioner.CreateAsync(TenantFile.Parse(County("refuse")), Ct)).Id.Value;
        await provisioner.CreateAsync(TenantFile.Parse(County("neighbour")), Ct);

        // A district left out while a retired school still names it.
        await Exec(source,
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind, status, home_school_id)
            select gen_random_uuid(), $1, 'kid@refuse.example.org', 'KID@REFUSE.EXAMPLE.ORG', 'kid@refuse.example.org', 'KID@REFUSE.EXAMPLE.ORG', true,
                   'stamp', 'stamp', 'adult', 'active', (select id from platform.school where tenant_id = $1 and name = 'North Elementary')
            """, t);
        TenantFile withoutDistrict = Edited("refuse", f =>
        {
            f["displayName"] = "Renamed";
            f["districts"] = new JsonArray();
            Drop(f, "schools", "name", "North Elementary");
        });
        (await Should.ThrowAsync<ProvisionRefusedException>(() => updater.UpdateAsync(withoutDistrict, write: true, Ct)))
            .Problems.ShouldHaveSingleItem().ShouldBe("districts[\"North Central SD\"]: isn't in the file, but 1 in platform.school refer to it, and a district can't be retired. Keep it in the file, or move those first.");
        (await Scalar<string>(source, "select display_name from platform.tenant where id = $1", t)).ShouldBe("Refuse County Youth Programs", "nothing was written");
        (await Scalar<bool>(source, "select is_active from platform.school where tenant_id = $1 and name = 'North Elementary'", t)).ShouldBeTrue();

        // The time zone: changed while provisioning, refused once open.
        (await updater.UpdateAsync(Edited("refuse", f => f["timezone"] = "America/Chicago"), write: true, Ct))
            .Changes.ShouldBe(["timezone is now \"America/Chicago\" (was \"America/New_York\")."]);
        await Exec(source, "update platform.tenant set status = 'active' where id = $1", t);
        (await Should.ThrowAsync<ProvisionRefusedException>(() => updater.UpdateAsync(Edited("refuse", f => f["timezone"] = "America/Denver"), write: false, Ct)))
            .Problems.ShouldHaveSingleItem().ShouldStartWith("timezone: refuse is active, and its time zone is America/Chicago.");

        // Another tenant's host, and a slug that isn't a tenant.
        TenantFile taking = Edited("refuse", f =>
        {
            f["timezone"] = "America/Chicago";
            f["domains"] = new JsonArray("refuse.example.org", "neighbour.example.org");
        });
        (await Should.ThrowAsync<ProvisionRefusedException>(() => updater.UpdateAsync(taking, write: true, Ct)))
            .Problems.ShouldBe(["domains: \"neighbour.example.org\" is another tenant's."]);
        (await Should.ThrowAsync<ProvisionRefusedException>(() => updater.UpdateAsync(TenantFile.Parse(County("nobody")), write: false, Ct)))
            .Problems.ShouldBe(["slug \"nobody\" isn't a tenant. A new one is made with create."]);
    }

    /// <summary>The county's file, changed as a test needs.</summary>
    private static TenantFile Edited(string slug, Action<JsonObject> change)
    {
        JsonObject file = JsonNode.Parse(County(slug), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!
            .AsObject();
        change(file);
        return TenantFile.Parse(file.ToJsonString());
    }

    private static JsonObject Item(JsonObject file, string list, string key, string value) =>
        file[list]!.AsArray().Single(n => (string?)n![key] == value)!.AsObject();

    private static void Drop(JsonObject file, string list, string key, string value)
    {
        JsonArray items = file[list]!.AsArray();
        items.Remove(items.Single(n => (string?)n![key] == value));
    }
}

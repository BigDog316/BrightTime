using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// The family dashboard from the API (D148). A household with two young people: the first is in a
/// program meeting tomorrow with a deadline in ten days, third in line for another, and offered a
/// place at a third that has a waiver to sign and a fee to pay; the second has an application in
/// draft. Each gets a card with just that; the read is audited; another household sees only its own.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class FamilyOverviewApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(string Email, Guid Id)> AdultAsync(string prefix)
    {
        string email = $"{prefix}-{ApiFixture.Letters()}@example.org";
        Guid id = Guid.NewGuid();
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'adult';
            """,
            ("u", id), ("t", api.Data.TenantId), ("e", email));
        return (email, id);
    }

    private async Task<HttpClient> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
    }

    [Fact]
    public async Task Each_young_person_gets_a_card_with_their_programs_meetings_deadlines_and_what_to_do()
    {
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");
        Guid tenant = api.Data.TenantId;
        Guid org = api.Data.Organisations.Where(o => o.Status == "approved").OrderBy(o => o.Id).First().Id;
        (string email, Guid owner) = await AdultAsync("family-owner");
        (string otherEmail, Guid otherOwner) = await AdultAsync("other-owner");
        // The households and their young people through the API, so their names are sealed as they would be.
        using HttpClient family = await SignedInAsync(email);
        using HttpClient other = await SignedInAsync(otherEmail);
        async Task<Guid> MemberAsync(HttpClient client, string role, string first, string born)
        {
            HttpResponseMessage added = await client.PostAsJsonAsync("api/v1/family-profile/members",
                new { role, firstName = first, lastName = "Overview", dateOfBirth = born }, Ct);
            added.StatusCode.ShouldBe(HttpStatusCode.Created, await added.Content.ReadAsStringAsync(Ct));
            return (await added.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }

        (await family.PutAsJsonAsync("api/v1/family-profile", new { householdSize = 3 }, Ct)).EnsureSuccessStatusCode();
        (await other.PutAsJsonAsync("api/v1/family-profile", new { householdSize = 2 }, Ct)).EnsureSuccessStatusCode();
        Guid ana = await MemberAsync(family, "youth", "Ana", "2014-05-10");
        Guid ben = await MemberAsync(family, "child", "Ben", "2017-02-03");
        Guid stranger = await MemberAsync(other, "youth", "Sol", "2013-01-20");
        Guid profile = await api.ScalarAsync<Guid>("select id from enrollment.family_profile where owner_user_id = @u", ("u", owner));
        Guid otherProfile = await api.ScalarAsync<Guid>("select id from enrollment.family_profile where owner_user_id = @u", ("u", otherOwner));
        Guid[] listings = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        string[] titles = ["Overview robotics", "Overview swimming", "Overview drama"];
        Guid waiver = Guid.NewGuid();
        Guid session = Guid.NewGuid();
        await api.ExecuteAsync(
            """
            insert into opportunity.listing (id, tenant_id, org_id, kind, slug, title, summary, status, published_at, modality, cost_model, cost_cents_min, registration_mode, capacity_total)
            select id, @t, @o, 'program', 'overview-' || replace(id::text, '-', ''), title, 'For the family dashboard.', 'published', now(), 'in_person',
                   case when title = 'Overview drama' then 'fixed' else 'free' end, case when title = 'Overview drama' then 4500 end, 'builtin', 20
              from unnest(@ls, @ts) as l(id, title);
            insert into opportunity.listing_session (id, tenant_id, listing_id, timezone, starts_on, start_time, end_time)
            values (@s, @t, @l1, 'America/New_York', current_date, '15:00', '16:00');
            insert into opportunity.listing_occurrence (tenant_id, listing_id, session_id, starts_at, ends_at, day_of_week, is_cancelled)
            values (@t, @l1, @s, now() + interval '1 day', now() + interval '1 day 1 hour', 1, false);
            insert into opportunity.listing_deadline (id, listing_id, deadline_kind, due_at) values (gen_random_uuid(), @l1, 'registration', now() + interval '10 days');
            insert into enrollment.enrollment (id, tenant_id, listing_id, family_member_id, org_id, seat_kind, waitlist_position, status)
            values (gen_random_uuid(), @t, @l1, @ana, @o, 'enrolled', null, 'active'),
                   (gen_random_uuid(), @t, @l2, @ana, @o, 'waitlist', 3, 'active'),
                   (gen_random_uuid(), @t, @l1, @stranger, @o, 'enrolled', null, 'active');
            insert into enrollment.application (id, tenant_id, listing_id, family_profile_id, family_member_id, status, submitted_at)
            values (gen_random_uuid(), @t, @l3, @p, @ana, 'offered', now()),
                   (gen_random_uuid(), @t, @l1, @p, @ben, 'draft', null);
            insert into enrollment.waiver (id, tenant_id, org_id, title, body_md, body_hash, status) values (@w, @t, @o, @wt, 'Body.', '\x01'::bytea, 'published');
            insert into enrollment.listing_waiver (listing_id, waiver_id, is_required) values (@l3, @w, true);
            insert into enrollment.fee_schedule (id, tenant_id, listing_id, label, amount_cents, is_default) values (gen_random_uuid(), @t, @l3, 'Term', 4500, true);
            """,
            ("p", profile), ("t", tenant), ("ana", ana), ("ben", ben), ("stranger", stranger),
            ("o", org), ("ls", listings), ("ts", titles), ("s", session), ("l1", listings[0]), ("l2", listings[1]), ("l3", listings[2]),
            ("w", waiver), ("wt", "Overview waiver " + ApiFixture.Letters()));
        try
        {
            HttpResponseMessage response = await family.GetAsync(new Uri("api/v1/family-profile/overview", UriKind.Relative), Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            JsonElement[] cards = [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray()];
            cards.Select(c => c.GetProperty("memberId").GetGuid()).ShouldBe([ana, ben], ignoreOrder: true);

            JsonElement first = cards.Single(c => c.GetProperty("memberId").GetGuid() == ana);
            first.GetProperty("firstName").GetString().ShouldBe("Ana");
            first.GetProperty("enrolled").EnumerateArray().Select(p => p.GetProperty("title").GetString()).ShouldBe(["Overview robotics"]);
            JsonElement waiting = first.GetProperty("waiting").EnumerateArray().Single();
            (waiting.GetProperty("title").GetString(), waiting.GetProperty("position").GetInt32()).ShouldBe(("Overview swimming", 3));
            first.GetProperty("next").GetProperty("title").GetString().ShouldBe("Overview robotics");
            first.GetProperty("deadlines").EnumerateArray().Single().GetProperty("kind").GetString().ShouldBe("registration");
            first.GetProperty("toDo").EnumerateArray().Select(a => (a.GetProperty("kind").GetString(), a.GetProperty("title").GetString()))
                .ShouldBe([("offer", "Overview drama"), ("waivers", "Overview drama"), ("fee", "Overview drama")], ignoreOrder: true);
            JsonElement fee = first.GetProperty("toDo").EnumerateArray().Single(a => a.GetProperty("kind").GetString() == "fee");
            fee.GetProperty("amountCents").GetInt32().ShouldBe(4500);

            // The second: a draft only, and the same deadline on that listing.
            JsonElement second = cards.Single(c => c.GetProperty("memberId").GetGuid() == ben);
            second.GetProperty("toDo").EnumerateArray().Select(a => a.GetProperty("kind").GetString()).ShouldBe(["draft"]);
            second.GetProperty("enrolled").GetArrayLength().ShouldBe(0);
            second.GetProperty("next").ValueKind.ShouldBe(JsonValueKind.Null);

            (await api.ScalarAsync<long>("select count(*) from platform.audit_event where action = 'enrollment.family_overview.read' and actor_id = @u and @a = any(subject_ids)",
                ("u", owner), ("a", ana))).ShouldBe(1);

            // Another household sees only its own young person.
            JsonElement theirs = await (await other.GetAsync(new Uri("api/v1/family-profile/overview", UriKind.Relative), Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
            theirs.EnumerateArray().Select(c => c.GetProperty("memberId").GetGuid()).ShouldBe([stranger]);
        }
        finally
        {
            await api.ExecuteAsync(
                """
                delete from enrollment.application where family_profile_id = any(@ps);
                delete from enrollment.enrollment where listing_id = any(@ls);
                delete from enrollment.listing_waiver where waiver_id = @w;
                delete from enrollment.waiver where id = @w;
                delete from enrollment.family_member where family_profile_id = any(@ps);
                delete from enrollment.family_profile where id = any(@ps);
                delete from opportunity.listing where id = any(@ls);
                """,
                ("ps", new[] { profile, otherProfile }), ("ls", listings), ("w", waiver));
        }
    }
}

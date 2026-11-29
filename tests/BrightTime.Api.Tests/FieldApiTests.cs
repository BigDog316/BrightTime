using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// Field collection from the API (D138), as the device will use it. The county's organiser runs a
/// campaign and assigns a young collector of 15 to a neighbourhood, supervised by the organiser;
/// a 12-year-old, a guardian-managed young person without the guardian's consent, and a
/// supervisor who isn't a cleared adult are refused. While the campaign plans, nothing syncs. Once
/// active, the collector's device takes the bundle and syncs 30 new assets in one batch; the same
/// batch again changes nothing; a confirmation of an asset and a photo follow, a second photo
/// refused. The organiser accepts a new asset (a proposed one in the inventory), the confirmation
/// (single observation, the photo waiting in the asset's review) and rejects one with a note; the
/// supervisor sees them; the assignment is submitted, sent back, submitted again and accepted, and
/// nothing more syncs.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class FieldApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private async Task<HttpClient> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        (await JsonAsync(response, status)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:" + code);

    private static async Task NoContentAsync(HttpResponseMessage response) =>
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync(Ct));

    /// <summary>A young person's account of the given age, perhaps with a verified guardian, who then decides for them.</summary>
    private async Task<string> YouthAsync(string prefix, int age, bool guardian = false)
    {
        string email = $"{prefix}-{ApiFixture.Letters()}@example.org";
        Guid id = Guid.NewGuid();
        DateOnly month = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-age).AddMonths(-2);
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind, birth_month)
            values (@u, @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'youth', @m);
            insert into identity.app_user_role (user_id, role_id) select @u, r.id from identity.app_role r where r.tenant_id = @t and r.name = 'youth';
            """,
            ("u", id), ("t", api.Data.TenantId), ("e", email), ("m", new DateOnly(month.Year, month.Month, 1)));
        if (guardian)
        {
            Guid parent = Guid.NewGuid();
            string parentEmail = $"parent-{ApiFixture.Letters()}@example.org";
            await api.ExecuteAsync(
                """
                insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                               security_stamp, concurrency_stamp, account_kind)
                values (@p, @t, @pe, upper(@pe), @pe, upper(@pe), true, 'stamp', 'concurrency', 'adult');
                insert into identity.guardian_link (id, tenant_id, guardian_user_id, child_user_id, relationship, status, verification_method, verified_at)
                values (gen_random_uuid(), @t, @p, @u, 'parent', 'verified', 'org_attested', now());
                """,
                ("p", parent), ("t", api.Data.TenantId), ("pe", parentEmail), ("u", id));
        }

        return email;
    }

    [Fact]
    public async Task A_young_collector_records_thirty_assets_offline_and_syncs_them_cleanly()
    {
        RequireDatabase();
        string hood = await api.ScalarAsync<string>(
            "select code::text || '|' || st_y(st_pointonsurface(boundary::geometry)) || '|' || st_x(st_pointonsurface(boundary::geometry)) from platform.neighbourhood where tenant_id = @t and kind = 'neighbourhood' and boundary is not null order by code limit 1",
            ("t", api.Data.TenantId));
        string[] parts = hood.Split('|');
        (string code, double lat, double lon) = (parts[0], double.Parse(parts[1], CultureInfo.InvariantCulture), double.Parse(parts[2], CultureInfo.InvariantCulture));
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        string collectorEmail = await YouthAsync("collector", 15);
        string youngerEmail = await YouthAsync("younger", 12);
        string managedEmail = await YouthAsync("managed", 15, guardian: true);
        string strangerEmail = $"stranger-{ApiFixture.Letters()}@example.org";
        await api.ExecuteAsync(
            """
            insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                                           security_stamp, concurrency_stamp, account_kind)
            values (gen_random_uuid(), @t, @e, upper(@e), @e, upper(@e), true, 'stamp', 'concurrency', 'adult');
            """,
            ("t", api.Data.TenantId), ("e", strangerEmail));

        // The organiser runs a campaign and assigns collectors; three assignments are refused.
        using HttpClient organiser = await SignedInAsync(Organiser);
        Guid campaign = (await JsonAsync(await organiser.PostAsJsonAsync("api/v1/organiser/field/campaigns",
                new { name = "Summer survey " + ApiFixture.Letters(), protocol = "Walk every street once.", startsOn = today.AddDays(-1), requiresPhoto = false, minCollectorAge = 14 }, Ct),
            HttpStatusCode.Created)).GetProperty("id").GetGuid();
        string assign = $"api/v1/organiser/field/campaigns/{campaign}/assignments";
        await ProblemAsync(await organiser.PostAsJsonAsync(assign, new { collectorEmail = youngerEmail, neighbourhood = code, supervisorEmail = Organiser }, Ct),
            HttpStatusCode.BadRequest, "field.too_young");
        await ProblemAsync(await organiser.PostAsJsonAsync(assign, new { collectorEmail = managedEmail, neighbourhood = code, supervisorEmail = Organiser }, Ct),
            HttpStatusCode.BadRequest, "field.no_location_consent");
        await ProblemAsync(await organiser.PostAsJsonAsync(assign, new { collectorEmail, neighbourhood = code, supervisorEmail = strangerEmail }, Ct),
            HttpStatusCode.BadRequest, "field.supervisor");
        Guid assignment = (await JsonAsync(await organiser.PostAsJsonAsync(assign, new { collectorEmail, neighbourhood = code, supervisorEmail = Organiser }, Ct),
            HttpStatusCode.Created)).GetProperty("id").GetGuid();

        // The collector's device: its assignment and bundle; while the campaign plans, nothing syncs.
        using HttpClient device = await SignedInAsync(collectorEmail);
        (await JsonAsync(await device.GetAsync(Relative("api/v1/field/assignments"), Ct))).EnumerateArray().Single().GetProperty("id").GetGuid().ShouldBe(assignment);
        JsonElement bundle = await JsonAsync(await device.GetAsync(Relative($"api/v1/field/assignments/{assignment}/bundle"), Ct));
        bundle.GetProperty("area").GetProperty("code").GetString().ShouldBe(code);
        bundle.GetProperty("protocol").GetString().ShouldBe("Walk every street once.");
        bundle.GetProperty("kinds").GetArrayLength().ShouldBe(17);

        string deviceId = "pixel-" + ApiFixture.Letters();
        object[] thirty = [.. Enumerable.Range(0, 30).Select(i => (object)new
        {
            clientRecordId = Guid.NewGuid(),
            assignmentId = assignment,
            kind = "new_asset",
            assetKind = i % 2 == 0 ? "park" : "playground",
            name = $"Corner green {i}",
            latitude = lat + (i * 0.00001),
            longitude = lon,
            accuracyM = 4.5m,
            capturedAt = DateTimeOffset.UtcNow.AddMinutes(-60 + i),
        })];
        JsonElement planning = await JsonAsync(await device.PostAsJsonAsync("api/v1/field/observations/batch", new { deviceId, observations = thirty.Take(1) }, Ct));
        planning[0].GetProperty("code").GetString().ShouldBe("field.campaign_not_active");
        await NoContentAsync(await organiser.PostAsJsonAsync($"api/v1/organiser/field/campaigns/{campaign}/status", new { status = "active" }, Ct));

        // Thirty in one batch, all created; the same batch again changes nothing.
        JsonElement first = await JsonAsync(await device.PostAsJsonAsync("api/v1/field/observations/batch", new { deviceId, observations = thirty }, Ct));
        first.EnumerateArray().ShouldAllBe(r => r.GetProperty("status").GetString() == "created");
        JsonElement again = await JsonAsync(await device.PostAsJsonAsync("api/v1/field/observations/batch", new { deviceId, observations = thirty }, Ct));
        again.EnumerateArray().ShouldAllBe(r => r.GetProperty("status").GetString() == "duplicate");
        again.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ShouldBe(first.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()));
        (await api.ScalarAsync<long>("select count(*) from landscape.field_observation where assignment_id = @a", ("a", assignment))).ShouldBe(30);

        // A confirmation of a verified asset, a record of no kind refused, and a photo once.
        using HttpClient inventory = await SignedInAsync(Organiser);
        Guid known = (await JsonAsync(await inventory.PostAsJsonAsync("api/v1/organiser/assets", new { kind = "library", name = "Branch library " + ApiFixture.Letters(), latitude = lat, longitude = lon }, Ct),
            HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await NoContentAsync(await inventory.PostAsync(Relative($"api/v1/organiser/assets/{known}/verify"), null, Ct));
        JsonElement more = await JsonAsync(await device.PostAsJsonAsync("api/v1/field/observations/batch", new
        {
            deviceId,
            observations = new object[]
            {
                new { clientRecordId = Guid.NewGuid(), assignmentId = assignment, kind = "confirm_asset", assetId = known, latitude = lat, longitude = lon, capturedAt = DateTimeOffset.UtcNow.AddMinutes(-5) },
                new { clientRecordId = Guid.NewGuid(), assignmentId = assignment, kind = "castle", latitude = lat, longitude = lon, capturedAt = DateTimeOffset.UtcNow },
            },
        }, Ct));
        more[0].GetProperty("status").GetString().ShouldBe("created");
        more[1].GetProperty("code").GetString().ShouldBe("field.kind");
        Guid confirmation = more[0].GetProperty("id").GetGuid();
        using (ByteArrayContent photo = new(BadgeTestImages.Png(600)))
        {
            photo.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            await NoContentAsync(await device.PostAsync(Relative($"api/v1/field/observations/{confirmation}/photo"), photo, Ct));
        }

        using (ByteArrayContent photo = new(BadgeTestImages.Png(600)))
        {
            photo.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            await ProblemAsync(await device.PostAsync(Relative($"api/v1/field/observations/{confirmation}/photo"), photo, Ct), HttpStatusCode.Conflict, "field.photo_taken");
        }

        // The organiser reviews: a new asset accepted into the inventory, the confirmation accepted, one rejected with a note.
        JsonElement queue = await JsonAsync(await organiser.GetAsync(Relative($"api/v1/organiser/field/review-queue?campaign={campaign}"), Ct));
        queue.GetArrayLength().ShouldBe(31);
        Guid newOne = first[0].GetProperty("id").GetGuid();
        string review = "api/v1/organiser/field/observations/{0}/review";
        await NoContentAsync(await organiser.PostAsJsonAsync(string.Format(CultureInfo.InvariantCulture, review, newOne), new { decision = "accept" }, Ct));
        (await api.ScalarAsync<string>(
                "select a.status || '/' || a.source || '/' || a.confidence from landscape.asset a join landscape.field_observation o on o.asset_id = a.id where o.id = @o",
                ("o", newOne)))
            .ShouldBe("proposed/field_collection/single_observation");
        await NoContentAsync(await organiser.PostAsJsonAsync(string.Format(CultureInfo.InvariantCulture, review, confirmation), new { decision = "accept" }, Ct));
        (await api.ScalarAsync<string>("select confidence || '/' || (last_observed_at is not null)::text from landscape.asset where id = @a", ("a", known))).ShouldBe("authoritative/true");
        (await api.ScalarAsync<long>("select count(*) from landscape.asset_photo where asset_id = @a and review_state = 'pending'", ("a", known))).ShouldBe(1);
        Guid rejected = first[1].GetProperty("id").GetGuid();
        await ProblemAsync(await organiser.PostAsJsonAsync(string.Format(CultureInfo.InvariantCulture, review, rejected), new { decision = "reject" }, Ct), HttpStatusCode.BadRequest, "field.note");
        await NoContentAsync(await organiser.PostAsJsonAsync(string.Format(CultureInfo.InvariantCulture, review, rejected), new { decision = "reject", note = "That's a car park." }, Ct));
        await ProblemAsync(await organiser.PostAsJsonAsync(string.Format(CultureInfo.InvariantCulture, review, rejected), new { decision = "accept" }, Ct), HttpStatusCode.Conflict, "field.reviewed");

        // The supervisor sees the assignment and its observations; the collector, how each was reviewed.
        JsonElement supervising = (await JsonAsync(await organiser.GetAsync(Relative("api/v1/field/supervising"), Ct))).EnumerateArray()
            .Single(s => s.GetProperty("assignment").GetProperty("id").GetGuid() == assignment);
        supervising.GetProperty("observations").GetArrayLength().ShouldBe(31);
        (await JsonAsync(await device.GetAsync(Relative($"api/v1/field/assignments/{assignment}/observations"), Ct))).EnumerateArray()
            .Single(o => o.GetProperty("id").GetGuid() == rejected).GetProperty("reviewNote").GetString().ShouldBe("That's a car park.");

        // Submitted, sent back, submitted again and accepted: nothing more syncs.
        await NoContentAsync(await device.PostAsync(Relative($"api/v1/field/assignments/{assignment}/submit"), null, Ct));
        await NoContentAsync(await organiser.PostAsJsonAsync($"api/v1/organiser/field/assignments/{assignment}/return", new { note = "Do the north side too." }, Ct));
        await NoContentAsync(await device.PostAsync(Relative($"api/v1/field/assignments/{assignment}/submit"), null, Ct));
        await NoContentAsync(await organiser.PostAsync(Relative($"api/v1/organiser/field/assignments/{assignment}/accept"), null, Ct));
        JsonElement late = await JsonAsync(await device.PostAsJsonAsync("api/v1/field/observations/batch", new
        {
            deviceId,
            observations = new object[] { new { clientRecordId = Guid.NewGuid(), assignmentId = assignment, kind = "new_asset", assetKind = "park", name = "Late green", latitude = lat, longitude = lon, capturedAt = DateTimeOffset.UtcNow } },
        }, Ct));
        late[0].GetProperty("code").GetString().ShouldBe("field.assignment_closed");

        // Organisers' routes are theirs.
        await ProblemAsync(await device.GetAsync(Relative("api/v1/organiser/field/campaigns"), Ct), HttpStatusCode.Forbidden, "field.forbidden");
    }
}

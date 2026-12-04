using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BrightTime.Api.Tests;

/// <summary>
/// District connections over the API (D158). Only the county's organisers reach them. While the
/// county's switch is off nothing can be made; once on, a connection is made switched off, whoever
/// made it can't switch it on, and a second organiser can. Its address can't carry a password.
/// A OneRoster connection that's on, with its credentials named and the fields matching needs, can
/// be asked to sync (D160); its runs are listed.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class DistrictApiTests(ApiFixture api)
{
    private const string Organiser = "organiser@kettle.example.org";
    private const string SecondOrganiser = "organiser2@kettle.example.org";
    private static readonly Uri Connections = new("api/v1/organiser/district-connections", UriKind.Relative);

    /// <summary>A file server's host key fingerprint, as ssh-keygen -l prints it (D170).</summary>
    private const string FilesHostKey = "SHA256:YYiKgzad388Taz+hbzfoQrOHebsapGjfayVFnUYymrw";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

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

    private Task SetCountySwitchAsync(bool on) => api.ExecuteAsync(
        """
        insert into platform.feature_flag (tenant_id, key, is_enabled)
        select id, 'integrations.district_connections', @on from platform.tenant
        on conflict (tenant_id, key) do update set is_enabled = excluded.is_enabled
        """, ("on", on));

    [Fact]
    public async Task One_organiser_records_it_and_another_switches_it_on()
    {
        RequireDatabase();
        string family = await api.NewAdultAsync();
        HttpClient someone = await SignedInAsync(family);
        await ProblemAsync(await someone.GetAsync(Connections, Ct), HttpStatusCode.Forbidden, "district.forbidden");

        HttpClient organiser = await SignedInAsync(Organiser);
        HttpClient second = await SignedInAsync(SecondOrganiser);
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        object connection = new
        {
            provider = "csv_sftp",
            name = "County-wide roster files",
            baseUrl = "sftp://files.kettle.example.org/rosters",
            purpose = "Matching enrolled students to the county's free after-school places by school and grade.",
            dataElements = new[] { "student_id", "grade", "school" },
            agreementReference = "KC-DPA-2026-01",
            agreementSignedOn = today.AddDays(-10),
            agreementExpiresOn = today.AddYears(1),
            privacyContactName = "Pat Reyes",
            privacyContactEmail = "privacy@kcsd.example.org",
            hostKey = FilesHostKey,
        };

        try
        {
            await SetCountySwitchAsync(false);
            (await JsonAsync(await organiser.GetAsync(Connections, Ct))).GetProperty("isOn").GetBoolean().ShouldBeFalse();
            await ProblemAsync(await organiser.PostAsJsonAsync(Connections, connection, Ct), HttpStatusCode.Conflict, "district.off");

            await SetCountySwitchAsync(true);
            await ProblemAsync(await organiser.PostAsJsonAsync(Connections, new
            {
                provider = "oneroster",
                name = "With a password",
                baseUrl = "https://user:secret@roster.example.org",
            }, Ct), HttpStatusCode.BadRequest, "district.address");

            // A file drop's host key (D170): only for files over SFTP, and only as a SHA-256 fingerprint.
            await ProblemAsync(await organiser.PostAsJsonAsync(Connections, new
            {
                provider = "csv_sftp",
                name = "Files with a short key",
                hostKey = "SHA256:abc",
            }, Ct), HttpStatusCode.BadRequest, "district.host_key");
            await ProblemAsync(await organiser.PostAsJsonAsync(Connections, new
            {
                provider = "oneroster",
                name = "An API with a host key",
                hostKey = FilesHostKey,
            }, Ct), HttpStatusCode.BadRequest, "district.host_key");

            JsonElement made = await JsonAsync(await organiser.PostAsJsonAsync(Connections, connection, Ct), HttpStatusCode.Created);
            made.GetProperty("isEnabled").GetBoolean().ShouldBeFalse();
            made.GetProperty("stillNeeds").GetArrayLength().ShouldBe(0);
            made.GetProperty("hostKey").GetString().ShouldBe(FilesHostKey);
            string id = made.GetProperty("id").GetString()!;
            await ProblemAsync(await organiser.PostAsJsonAsync(Connections, connection, Ct), HttpStatusCode.Conflict, "district.duplicate");

            await ProblemAsync(await organiser.PostAsync(new Uri($"{Connections}/{id}/enable", UriKind.Relative), null, Ct), HttpStatusCode.Forbidden, "district.own");
            (await second.PostAsync(new Uri($"{Connections}/{id}/enable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            JsonElement on = await JsonAsync(await organiser.GetAsync(new Uri($"{Connections}/{id}", UriKind.Relative), Ct));
            on.GetProperty("isEnabled").GetBoolean().ShouldBeTrue();
            on.GetProperty("dataElements").EnumerateArray().Select(e => e.GetString()).ShouldBe(["student_id", "grade", "school"]);

            (await second.PostAsync(new Uri($"{Connections}/{id}/disable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await JsonAsync(await organiser.GetAsync(new Uri($"{Connections}/{id}", UriKind.Relative), Ct))).GetProperty("switchedOffReason").GetString()
                .ShouldBe("organiser");
            await ProblemAsync(await organiser.GetAsync(new Uri($"{Connections}/{Guid.NewGuid()}", UriKind.Relative), Ct), HttpStatusCode.NotFound, "district.not_found");
        }
        finally
        {
            await SetCountySwitchAsync(false);
        }
    }

    [Fact]
    public async Task A_ready_oneroster_connection_that_is_on_can_be_asked_to_sync()
    {
        RequireDatabase();
        HttpClient organiser = await SignedInAsync(Organiser);
        HttpClient second = await SignedInAsync(SecondOrganiser);
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        await api.ExecuteAsync("delete from integration.district_connection where provider = 'oneroster' and district_id is null");
        var connection = new
        {
            provider = "oneroster",
            name = "County OneRoster",
            baseUrl = "https://roster.kettle.example.org/ims/oneroster/rostering/v1p2",
            purpose = "Filling in grade and school for young people their families have added, from the district's roster.",
            dataElements = new[] { "student_id", "first_name", "last_name", "guardian_email", "grade" },
            agreementReference = "KC-DPA-2026-02",
            agreementSignedOn = today.AddDays(-10),
            agreementExpiresOn = today.AddYears(1),
            privacyContactName = "Pat Reyes",
            privacyContactEmail = "privacy@kcsd.example.org",
            credentialRef = "kettle.oneroster",
        };

        try
        {
            await SetCountySwitchAsync(true);
            await ProblemAsync(await organiser.PostAsJsonAsync(Connections, connection with { credentialRef = "client_secret=abc123" }, Ct),
                HttpStatusCode.BadRequest, "district.credential_ref");
            JsonElement made = await JsonAsync(await organiser.PostAsJsonAsync(Connections, connection, Ct), HttpStatusCode.Created);
            made.GetProperty("credentialRef").GetString().ShouldBe("kettle.oneroster");
            made.GetProperty("syncNeeds").GetArrayLength().ShouldBe(0);
            string id = made.GetProperty("id").GetString()!;
            Uri sync = new($"{Connections}/{id}/sync", UriKind.Relative);
            Uri runs = new($"{Connections}/{id}/runs", UriKind.Relative);

            await ProblemAsync(await organiser.PostAsync(sync, null, Ct), HttpStatusCode.Conflict, "district.sync_off");
            (await second.PostAsync(new Uri($"{Connections}/{id}/enable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

            HttpResponseMessage asked = await organiser.PostAsync(sync, null, Ct);
            asked.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            asked.Headers.Location!.ToString().ShouldEndWith($"/{id}/runs");
            (await api.ScalarAsync<long>(
                    "select count(*) from platform.job where job_type = 'integration.roster_sync' and payload->>'connectionId' = @id", ("id", id)))
                .ShouldBe(2, "tonight's, booked when it was switched on, and the one asked for");
            (await JsonAsync(await organiser.GetAsync(runs, Ct))).GetArrayLength().ShouldBe(0, "the worker hasn't run it");
            await ProblemAsync(await organiser.GetAsync(new Uri($"{Connections}/{Guid.NewGuid()}/runs", UriKind.Relative), Ct), HttpStatusCode.NotFound, "district.not_found");

            HttpClient someone = await SignedInAsync(await api.NewAdultAsync());
            await ProblemAsync(await someone.PostAsync(sync, null, Ct), HttpStatusCode.Forbidden, "district.forbidden");

            // Its data can be removed only once it's off (D161).
            Uri purge = new($"{Connections}/{id}/purge", UriKind.Relative);
            await ProblemAsync(await organiser.PostAsync(purge, null, Ct), HttpStatusCode.Conflict, "district.purge_on");
            (await organiser.PostAsync(new Uri($"{Connections}/{id}/disable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await organiser.PostAsync(purge, null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await api.ScalarAsync<long>(
                    "select count(*) from platform.job where job_type = 'integration.district_purge' and payload->>'connectionId' = @id", ("id", id)))
                .ShouldBe(1);
            (await JsonAsync(await organiser.GetAsync(new Uri($"{Connections}/{id}", UriKind.Relative), Ct))).GetProperty("remembered").GetInt32().ShouldBe(0);
        }
        finally
        {
            await SetCountySwitchAsync(false);
        }
    }

    [Fact]
    public async Task An_EdFi_connection_reads_through_its_API_Profile_and_syncs_once_it_has_one()
    {
        RequireDatabase();
        HttpClient organiser = await SignedInAsync(Organiser);
        HttpClient second = await SignedInAsync(SecondOrganiser);
        DateOnly today = DateOnly.FromDateTime(DateTime.UtcNow);
        await api.ExecuteAsync("delete from integration.district_connection where provider = 'edfi' and district_id is null");
        var connection = new
        {
            provider = "edfi",
            name = "County Ed-Fi",
            baseUrl = "https://edfi.kettle.example.org/api/data/v3",
            purpose = "Filling in grade and school for young people their families have added, from the district's roster.",
            dataElements = new[] { "student_id", "first_name", "last_name", "guardian_email", "grade" },
            agreementReference = "KC-DPA-2026-03",
            agreementSignedOn = today.AddDays(-10),
            agreementExpiresOn = today.AddYears(1),
            privacyContactName = "Pat Reyes",
            privacyContactEmail = "privacy@kcsd.example.org",
            credentialRef = "kettle.edfi",
            apiProfile = (string?)null,
        };

        try
        {
            await SetCountySwitchAsync(true);
            await ProblemAsync(await organiser.PostAsJsonAsync(Connections, connection with { apiProfile = "brighttime roster" }, Ct),
                HttpStatusCode.BadRequest, "district.api_profile");
            await ProblemAsync(await organiser.PostAsJsonAsync(Connections, new
            {
                provider = "csv_sftp",
                name = "Files with a profile",
                apiProfile = "BrightTime-Roster",
            }, Ct), HttpStatusCode.BadRequest, "district.api_profile");

            JsonElement made = await JsonAsync(await organiser.PostAsJsonAsync(Connections, connection, Ct), HttpStatusCode.Created);
            made.GetProperty("syncNeeds").EnumerateArray().Select(n => n.GetString()).ShouldBe(["profile"]);
            string id = made.GetProperty("id").GetString()!;
            (await organiser.PutAsJsonAsync(new Uri($"{Connections}/{id}", UriKind.Relative), connection with { apiProfile = "BrightTime-Roster" }, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.NoContent);
            JsonElement saved = await JsonAsync(await organiser.GetAsync(new Uri($"{Connections}/{id}", UriKind.Relative), Ct));
            saved.GetProperty("apiProfile").GetString().ShouldBe("BrightTime-Roster");
            saved.GetProperty("syncNeeds").GetArrayLength().ShouldBe(0);

            (await second.PostAsync(new Uri($"{Connections}/{id}/enable", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await organiser.PostAsync(new Uri($"{Connections}/{id}/sync", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await api.ScalarAsync<long>(
                    "select count(*) from platform.job where job_type = 'integration.roster_sync' and payload->>'connectionId' = @id", ("id", id)))
                .ShouldBe(2, "tonight's, booked when it was switched on, and the one asked for");

            // A new profile is a change of terms: it switches the connection off for someone else to look at.
            (await organiser.PutAsJsonAsync(new Uri($"{Connections}/{id}", UriKind.Relative), connection with { apiProfile = "BrightTime-Wider" }, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await JsonAsync(await organiser.GetAsync(new Uri($"{Connections}/{id}", UriKind.Relative), Ct))).GetProperty("isEnabled").GetBoolean().ShouldBeFalse();
        }
        finally
        {
            await SetCountySwitchAsync(false);
        }
    }
}

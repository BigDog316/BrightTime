using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BrightTime.Api.Applications;
using BrightTime.SharedKernel.Ids;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Api.Tests;

/// <summary>
/// The August opening (D155), in small: more families apply at once than the county's gate lets
/// through. Some wait their turn, the rest are told to try again in a moment, nobody gets an
/// error, nothing is lost, and trying again with the same Idempotency-Key makes no second
/// application.
/// </summary>
/// <remarks>Families are new adult accounts; the listing is the last builtin one at an approved organisation.</remarks>
[Collection(ApiDatabase.Name)]
public sealed class RegistrationOpeningTests(ApiFixture api)
{
    private const int Places = 2;
    private const int Queue = 4;
    private const int Families = 10;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private Guid Listing() =>
        api.Data.Listings.Last(l => l.Status == "published" && l.RegistrationMode == "builtin"
            && api.Data.Organisations.Single(o => o.Id == l.OrgId).Status == "approved").Id;

    [Fact]
    public async Task A_surge_of_applications_waits_its_turn_or_is_told_to_try_again_and_every_family_gets_exactly_one()
    {
        RequireDatabase();
        await using WebApplicationFactory<Program> host = api.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Registration:Admission:Concurrent", Places.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Registration:Admission:Queue", Queue.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Registration:Admission:MaxWaitSeconds", "60");
            b.UseSetting("Registration:Admission:RetryAfterSeconds", "5");
        });
        Guid listing = Listing();
        TenantId tenant = new(api.Data.TenantId);

        // Ten families, each with a child and a draft-to-be.
        List<Family> families = [];
        for (int i = 0; i < Families; i++)
        {
            families.Add(await FamilyAsync(host, i));
        }

        // The county's places are all taken, so the evening's first wave queues or is turned away.
        RegistrationAdmission gate = host.Services.GetRequiredService<RegistrationAdmission>();
        IDisposable[] held = [(await gate.EnterAsync(tenant, Ct))!, (await gate.EnterAsync(tenant, Ct))!];
        Task<HttpResponseMessage>[] wave = [.. families.Select(f => CreateAsync(f))];

        // Past the queue's four, each is told at once: 503, Retry-After, and the reason.
        HttpResponseMessage[] refused = [];
        for (int tries = 0; tries < 200 && refused.Length < Families - Queue; tries++)
        {
            await Task.Delay(25, Ct);
            refused = [.. wave.Where(t => t.IsCompleted).Select(t => t.Result)];
        }

        refused.Length.ShouldBe(Families - Queue);
        foreach (HttpResponseMessage response in refused)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(5));
            JsonElement problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            problem.GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:registration.busy");
            problem.GetProperty("retryAfter").GetInt32().ShouldBe(5);
        }

        // The places come free: the four waiting go through, never more than two at once.
        foreach (IDisposable place in held)
        {
            place.Dispose();
        }

        HttpResponseMessage[] answered = await Task.WhenAll(wave);
        answered.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(Queue);
        answered.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Created || r.StatusCode == HttpStatusCode.ServiceUnavailable);

        // Everyone tries again with the key they kept, spread out as Retry-After spreads them: the
        // refused get theirs, the rest the same one back.
        List<HttpResponseMessage> again = [];
        for (int i = 0; i < Families; i++)
        {
            again.Add(await CreateAsync(families[i]));
            again[i].StatusCode.ShouldBe(answered[i].StatusCode == HttpStatusCode.Created ? HttpStatusCode.OK : HttpStatusCode.Created, await again[i].Content.ReadAsStringAsync(Ct));
        }

        gate.PeakRunning(tenant).ShouldBeLessThanOrEqualTo(Places);
        foreach (Family family in families)
        {
            (await api.ScalarAsync<long>("select count(*) from enrollment.application where listing_id = @l and family_member_id = @m", ("l", listing), ("m", family.Member))).ShouldBe(1);
        }

        // Each refusal is on the audit record as one, with its reason.
        (await api.ScalarAsync<long>(
            "select count(*) from platform.audit_event where action = 'enrollment.application.changed' and outcome = 'deny' and reason = 'registration.busy' and actor_id = any(@a)",
            ("a", families.Select(f => f.User).ToArray()))).ShouldBe(Families - Queue);

        foreach (HttpResponseMessage response in answered.Concat(again))
        {
            response.Dispose();
        }

        foreach (Family family in families)
        {
            family.Client.Dispose();
        }

        async Task<HttpResponseMessage> CreateAsync(Family family)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, new Uri("api/v1/applications", UriKind.Relative))
            {
                Content = JsonContent.Create(new { listingId = listing, memberId = family.Member }),
            };
            request.Headers.Add("Idempotency-Key", family.Key);
            return await family.Client.SendAsync(request, Ct);
        }
    }

    private async Task<Family> FamilyAsync(WebApplicationFactory<Program> host, int i)
    {
        string email = await api.NewAdultAsync("opening");
        string password = await api.SetPasswordAsync(email);
        Guid user = await api.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", email));

        // This host signs its own tokens, so the family signs in here.
        HttpClient client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"https://{ApiFixture.Host}/"), AllowAutoRedirect = false });
        HttpResponseMessage signIn = await client.PostAsJsonAsync("api/v1/auth/token", new { email, password }, Ct);
        signIn.StatusCode.ShouldBe(HttpStatusCode.OK, await signIn.Content.ReadAsStringAsync(Ct));
        ApiFixture.WithBearer(client, (await signIn.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!);

        (await client.PutAsJsonAsync("api/v1/family-profile", new { householdSize = 2 }, Ct)).EnsureSuccessStatusCode();
        string tenYearsAgo = DateTime.UtcNow.AddYears(-10).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        HttpResponseMessage member = await client.PostAsJsonAsync("api/v1/family-profile/members",
            new { role = "youth", firstName = "Ada" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), lastName = "Opening", dateOfBirth = tenYearsAgo, grade = 5 }, Ct);
        member.StatusCode.ShouldBe(HttpStatusCode.Created, await member.Content.ReadAsStringAsync(Ct));
        Guid memberId = (await member.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        return new Family(client, user, memberId, "opening-" + Guid.NewGuid().ToString("N"));
    }

    private sealed record Family(HttpClient Client, Guid User, Guid Member, string Key);
}

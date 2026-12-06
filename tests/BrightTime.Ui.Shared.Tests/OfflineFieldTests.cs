using System.Net;
using System.Text;
using System.Text.Json;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Field;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.Platform;
using BrightTime.Ui.Shared.State;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// Field capture on the phone (D139): an assignment taken offline, places recorded without a
/// signal, sealed, sent once in batches of a hundred, photos following, refusals kept to look at,
/// and records that wait for their own collector's session.
/// </summary>
public sealed class OfflineFieldTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static readonly Guid Assignment = Guid.Parse("f1e10000-0000-0000-0000-0000000000a1");
    private static readonly Guid Campaign = Guid.Parse("f1e10000-0000-0000-0000-0000000000c1");
    private static readonly Guid Hood = Guid.Parse("f1e10000-0000-0000-0000-0000000000d1");
    internal static readonly Guid MillPark = Guid.Parse("f1e10000-0000-0000-0000-0000000000e1");
    private static readonly Guid Courts = Guid.Parse("f1e10000-0000-0000-0000-0000000000e2");
    internal static readonly Guid Benches = Guid.Parse("f1e10000-0000-0000-0000-0000000000f1");
    private static readonly Guid Lights = Guid.Parse("f1e10000-0000-0000-0000-0000000000f2");

    /// <summary>A photo as the camera would give it, with a marker to look for in storage.</summary>
    internal static readonly byte[] Photo = [0xFF, 0xD8, 0xFF, .. "PHOTO-MARKER-OF-THE-SWINGS"u8, 0xFF, 0xD9];

    private const string OtherPerson = """{"id":"0b3c8f5e-0000-0000-0000-000000000002","userName":"pat@example.net","accountKind":"adult","locale":null,"roles":[],"permissions":[],"organisations":[]}""";

    internal static readonly string AssignmentJson = $$"""
        {"id":"{{Assignment}}","campaignId":"{{Campaign}}","campaignName":"Parks survey","campaignStatus":"active",
         "collectorUserId":"0b3c8f5e-0000-0000-0000-000000000001","supervisorUserId":null,"neighbourhoodId":"{{Hood}}","state":"assigned",
         "assignedAt":"2026-11-28T15:00:00Z","submittedAt":null,"completedAt":null,"reviewNote":null,"observations":0,"pending":0}
        """;

    // The server's outline serialises its (longitude, latitude) pairs as empty objects: the phone ignores the rings.
    internal static readonly string Bundle = $$"""
        {"assignment":{{AssignmentJson}},"protocol":"Stay with your supervisor.\nPhotograph places, not people.","targetKinds":["park","playground"],
         "requiresPhoto":false,"endsOn":"2026-12-20",
         "area":{"id":"{{Hood}}","code":"riverside","name":"Riverside","rings":[[{},{},{}]],"centroidLongitude":-73.9,"centroidLatitude":42.1},
         "assets":[{"id":"{{MillPark}}","kind":"park","name":"Mill Park","address":"1 Mill St","latitude":42.101,"longitude":-73.901,"status":"verified"},
                   {"id":"{{Courts}}","kind":"playground","name":"River Courts","address":null,"latitude":42.2,"longitude":-73.8,"status":"proposed"}],
         "features":[{"id":"{{Benches}}","code":"benches","name":"Benches"},{"id":"{{Lights}}","code":"lighting","name":"Lighting"}],
         "kinds":["park","playground"]}
        """;

    /// <summary>The server's side: what it has taken, by device and client id, and what it refuses.</summary>
    internal sealed class Server
    {
        /// <summary>Observation ids handed out in order; each has its photo route.</summary>
        public List<Guid> Pool { get; } = [.. Enumerable.Range(1, 260).Select(i => new Guid($"0b5e0000-0000-0000-0000-{i:x12}"))];

        public Dictionary<(string Device, Guid Client), Guid> Taken { get; } = [];

        public Dictionary<Guid, string> Names { get; } = [];

        public Dictionary<Guid, byte[]> Photos { get; } = [];

        public List<JsonElement> Batches { get; } = [];

        /// <summary>Records named here are refused, with the code.</summary>
        public Dictionary<string, string> Refuse { get; } = [];

        /// <summary>Photos of records named here are refused, with the code.</summary>
        public Dictionary<string, string> RefusePhoto { get; } = [];

        /// <summary>The next batch is taken, and its answer never arrives.</summary>
        public bool LoseAnswer { get; set; }
    }

    internal static (FakeApi Api, Server Server) Fake()
    {
        Server server = new();
        FakeApi api = new FakeApi()
            .Json(HttpMethod.Get, "public/tenant", FakeApi.Tenant)
            .Json(HttpMethod.Post, "auth/token", FakeApi.Tokens)
            .Json(HttpMethod.Post, "auth/token/refresh", FakeApi.Renewed)
            .On(HttpMethod.Post, "auth/logout", _ => FakeApi.Respond(HttpStatusCode.NoContent))
            .Json(HttpMethod.Get, "me", FakeApi.Me("youth"))
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities)
            .Json(HttpMethod.Get, "field/assignments", "[" + AssignmentJson + "]")
            .Json(HttpMethod.Get, $"field/assignments/{Assignment}/bundle", Bundle)
            .Json(HttpMethod.Get, $"field/assignments/{Assignment}/observations", $$"""
                [{"id":"{{server.Pool[^1]}}","assignmentId":"{{Assignment}}","campaignName":"Parks survey","kind":"new_asset","assetId":null,"assetName":null,
                  "assetKind":"park","name":"Swings by the river","features":[],"note":null,"latitude":42.1,"longitude":-73.9,"accuracyM":6,
                  "capturedAt":"2026-11-29T15:00:00Z","hasPhoto":false,"reviewState":"rejected","reviewNote":"It's a private garden.","outsideArea":false}]
                """)
            .On(HttpMethod.Post, "field/observations/batch", request =>
            {
                JsonElement body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement.Clone();
                server.Batches.Add(body);
                string device = body.GetProperty("deviceId").GetString()!;
                List<string> answers = [];
                foreach (JsonElement o in body.GetProperty("observations").EnumerateArray())
                {
                    Guid client = o.GetProperty("clientRecordId").GetGuid();
                    string label = o.GetProperty("name").GetString() ?? o.GetProperty("assetId").GetGuid().ToString();
                    if (server.Taken.TryGetValue((device, client), out Guid first))
                    {
                        answers.Add($$"""{"clientRecordId":"{{client}}","id":"{{first}}","status":"duplicate","code":null}""");
                    }
                    else if (server.Refuse.TryGetValue(label, out string? code))
                    {
                        answers.Add($$"""{"clientRecordId":"{{client}}","id":null,"status":"refused","code":"{{code}}"}""");
                    }
                    else
                    {
                        Guid id = server.Pool[server.Taken.Count];
                        server.Taken[(device, client)] = id;
                        server.Names[id] = label;
                        answers.Add($$"""{"clientRecordId":"{{client}}","id":"{{id}}","status":"created","code":null}""");
                    }
                }

                if (server.LoseAnswer)
                {
                    server.LoseAnswer = false;
                    throw new HttpRequestException("The connection dropped before the answer.");
                }

                return FakeApi.Respond(HttpStatusCode.OK, "[" + string.Join(',', answers) + "]");
            });
        foreach (Guid id in server.Pool)
        {
            api.On(HttpMethod.Post, $"field/observations/{id}/photo", request =>
            {
                string name = server.Names.GetValueOrDefault(id, "");
                if (server.RefusePhoto.TryGetValue(name, out string? code))
                {
                    return FakeApi.Problem(code == "field.photo_taken" ? HttpStatusCode.Conflict : HttpStatusCode.Forbidden, code);
                }

                if (server.Photos.ContainsKey(id))
                {
                    return FakeApi.Problem(HttpStatusCode.Conflict, "field.photo_taken");
                }

                request.Content!.Headers.ContentType!.MediaType.ShouldBe("image/jpeg");
                server.Photos[id] = request.Content.ReadAsByteArrayAsync().Result;
                return FakeApi.Respond(HttpStatusCode.NoContent);
            });
        }

        return (api, server);
    }

    /// <summary>Where the collector stands, about six metres either way.</summary>
    internal sealed class Standing : IFieldLocation
    {
        public Task<GeoFix?> FixAsync(CancellationToken cancellationToken = default) => Task.FromResult<GeoFix?>(new GeoFix(42.1003, -73.9004, 6.37));
    }

    internal sealed class Camera : IPhotoCapture
    {
        public bool IsSupported => true;

        public Task<byte[]?> TakeAsync(CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(Photo);
    }

    private static async Task<(ServiceProvider App, OfflineField Field)> StartAsync(FakeApi api)
    {
        ServiceProvider app = api.Services(s =>
        {
            s.AddSingleton<IFieldLocation, Standing>();
            s.AddSingleton<IPhotoCapture, Camera>();
            s.AddSingleton<NavigationManager, TestNavigation>();
        });
        (await app.GetRequiredService<AppSession>().SignInAsync("teen@example.net", "pw", Ct)).ShouldBeNull();
        return (app, app.GetRequiredService<OfflineField>());
    }

    private static readonly GeoFix Here = new(42.1003, -73.9004, 6.37);

    private static FieldDraft NewPlace(string name) => new(Assignment, "new_asset", null, "park", name, [Benches], null);

    [Fact]
    public async Task Thirty_places_recorded_without_a_signal_are_sent_once_and_their_photos_follow()
    {
        (FakeApi api, Server server) = Fake();
        using (api)
        {
            (ServiceProvider app, OfflineField field) = await StartAsync(api);
            await using (app)
            {
                FieldPack pack = (await field.TakeOfflineAsync(Assignment, Ct)).Value!;
                (pack.Bundle.Area!.Name, pack.Bundle.Assets.Count, pack.Bundle.Features.Count, pack.Bundle.Kinds.Count).ShouldBe(("Riverside", 2, 2, 2));

                // No signal: twenty-eight new places, two with photos, one seen as it is and one found closed.
                api.Offline = true;
                for (int i = 0; i < 28; i++)
                {
                    (await field.RecordAsync(NewPlace($"Pocket park {i}"), Here, i < 2 ? Photo : null, Ct)).ShouldNotBeNull();
                }

                (await field.RecordAsync(new FieldDraft(Assignment, "confirm_asset", MillPark, null, null, [Benches, Lights], "Two benches."), Here, null, Ct))!.Label.ShouldBe("Mill Park");
                (await field.RecordAsync(new FieldDraft(Assignment, "asset_closed", Courts, null, null, [], "Fenced off."), Here, null, Ct))!.Label.ShouldBe("River Courts");

                // Only ciphertext on the phone: no place, neighbourhood or photo readable in any blob.
                MemoryBlobStore blobs = (MemoryBlobStore)app.GetRequiredService<IBlobStore>();
                blobs.Blobs.Count.ShouldBe(4);
                foreach (byte[] blob in blobs.Blobs.Values)
                {
                    string raw = Encoding.UTF8.GetString(blob);
                    raw.ShouldNotContain("Pocket park");
                    raw.ShouldNotContain("Riverside");
                    raw.ShouldNotContain("PHOTO-MARKER");
                    raw.ShouldNotContain(Convert.ToBase64String(Photo)[..12]);
                }

                FieldSyncSummary offline = await field.SyncAsync(Ct);
                (offline.Offline, offline.Pending, offline.Sent).ShouldBe((true, 30, 0));
                api.Offline = false;

                // The server takes the batch and the answer is lost: everything is still waiting.
                server.LoseAnswer = true;
                FieldSyncSummary lost = await field.SyncAsync(Ct);
                (lost.Offline, lost.Pending).ShouldBe((true, 30));
                server.Taken.Count.ShouldBe(30);

                // Sent again: all duplicates, nothing twice; then the photos.
                FieldSyncSummary sent = await field.SyncAsync(Ct);
                (sent.Sent, sent.Photos, sent.Problems, sent.Pending, sent.PhotosWaiting, sent.Offline).ShouldBe((30, 2, 0, 0, 0, false));
                server.Taken.Count.ShouldBe(30);
                server.Photos.Count.ShouldBe(2);
                server.Photos.Values.ShouldAllBe(p => p.SequenceEqual(Photo));
                server.Photos.Keys.Select(k => server.Names[k]).Order().ShouldBe(["Pocket park 0", "Pocket park 1"]);

                // What went: the position and its accuracy, the kind, the features; one device id, never the sign-in one.
                JsonElement confirm = server.Batches[^1].GetProperty("observations").EnumerateArray().Single(o => o.GetProperty("kind").GetString() == "confirm_asset");
                (confirm.GetProperty("assetId").GetGuid(), confirm.GetProperty("latitude").GetDouble(), confirm.GetProperty("accuracyM").GetDecimal()).ShouldBe((MillPark, 42.1003, 6.4m));
                confirm.GetProperty("features").EnumerateArray().Select(f => f.GetGuid()).ShouldBe([Benches, Lights]);
                server.Batches.Select(b => b.GetProperty("deviceId").GetString()!).Distinct().ShouldHaveSingleItem().ShouldStartWith("app-");

                // Nothing left behind: the photos are gone from the phone, and a send with nothing waiting sends nothing.
                blobs.Blobs.Keys.ShouldNotContain(k => k.Contains(".photo.", StringComparison.Ordinal));
                int batches = server.Batches.Count;
                (await field.SyncAsync(Ct)).Sent.ShouldBe(0);
                server.Batches.Count.ShouldBe(batches);
            }
        }
    }

    [Fact]
    public async Task What_the_server_refuses_is_kept_to_look_at_and_records_wait_for_their_own_collector()
    {
        (FakeApi api, Server server) = Fake();
        using (api)
        {
            (ServiceProvider app, OfflineField field) = await StartAsync(api);
            await using (app)
            {
                await field.TakeOfflineAsync(Assignment, Ct);
                MemoryBlobStore blobs = (MemoryBlobStore)app.GetRequiredService<IBlobStore>();

                // A draft that doesn't fit the pack isn't recorded: a place not in it, a kind the campaign doesn't look for, no name.
                (await field.RecordAsync(new FieldDraft(Assignment, "confirm_asset", Guid.NewGuid(), null, null, [], null), Here, null, Ct)).ShouldBeNull();
                (await field.RecordAsync(new FieldDraft(Assignment, "new_asset", null, "library", "Old library", [], null), Here, null, Ct)).ShouldBeNull();
                (await field.RecordAsync(new FieldDraft(Assignment, "new_asset", null, "park", "  ", [], null), Here, null, Ct)).ShouldBeNull();

                // Taken back before sending: the record and its photo go.
                FieldRecord mistake = (await field.RecordAsync(NewPlace("Wrong place"), Here, Photo, Ct))!;
                await field.ForgetAsync(mistake.ClientRecordId, Ct);
                (await field.QueueAsync()).ShouldBeEmpty();
                blobs.Blobs.Keys.ShouldNotContain(k => k.Contains(".photo.", StringComparison.Ordinal));

                // A hundred and one go as a hundred, then one. One record is refused, one photo is refused, one was already there.
                for (int i = 0; i < 98; i++)
                {
                    await field.RecordAsync(NewPlace($"Lot {i}"), Here, null, Ct);
                }

                await field.RecordAsync(NewPlace("Closed gate"), Here, Photo, Ct);
                await field.RecordAsync(NewPlace("No consent"), Here, Photo, Ct);
                await field.RecordAsync(NewPlace("Sent before"), Here, Photo, Ct);
                server.Refuse["Closed gate"] = "field.campaign_not_active";
                server.RefusePhoto["No consent"] = "field.no_media_consent";
                server.RefusePhoto["Sent before"] = "field.photo_taken";

                FieldSyncSummary sent = await field.SyncAsync(Ct);
                server.Batches.Select(b => b.GetProperty("observations").GetArrayLength()).ShouldBe([100, 1]);
                (sent.Sent, sent.Problems, sent.Photos, sent.Pending, sent.PhotosWaiting).ShouldBe((100, 2, 1, 0, 0));
                (await field.ProblemsAsync()).Select(p => (p.Label, p.Code, p.IsPhoto)).ShouldBe(
                    [("Closed gate", "field.campaign_not_active", false), ("No consent", "field.no_media_consent", true)]);
                blobs.Blobs.Keys.ShouldNotContain(k => k.Contains(".photo.", StringComparison.Ordinal));
                await field.DismissProblemsAsync();
                (await field.ProblemsAsync()).ShouldBeEmpty();

                // Recorded, then signed out: it waits on the phone, and nothing is sent.
                await field.RecordAsync(NewPlace("After dark"), Here, null, Ct);
                AppSession session = app.GetRequiredService<AppSession>();
                await session.SignOutAsync(Ct);
                field.Collector.ShouldBeNull();
                (await field.QueueAsync()).ShouldBeEmpty();
                (await field.SyncAsync(Ct)).SignedOut.ShouldBeTrue();
                int batches = server.Batches.Count;

                // Someone else signs in on the phone: they see none of it, and send none of it.
                api.Json(HttpMethod.Get, "me", OtherPerson);
                (await session.SignInAsync("pat@example.net", "pw", Ct)).ShouldBeNull();
                (await field.QueueAsync()).ShouldBeEmpty();
                (await field.PacksAsync()).ShouldBeEmpty();
                (await field.SyncAsync(Ct)).Sent.ShouldBe(0);
                server.Batches.Count.ShouldBe(batches);
                await session.SignOutAsync(Ct);

                // The collector again: it goes.
                api.Json(HttpMethod.Get, "me", FakeApi.Me("youth"));
                (await session.SignInAsync("teen@example.net", "pw", Ct)).ShouldBeNull();
                (await field.QueueAsync()).Single().Label.ShouldBe("After dark");
                (await field.SyncAsync(Ct)).Sent.ShouldBe(1);
            }
        }
    }

    [Fact]
    public async Task The_screens_show_the_assignment_its_protocol_the_record_form_and_what_the_county_decided()
    {
        (FakeApi api, _) = Fake();
        using (api)
        {
            (ServiceProvider app, OfflineField field) = await StartAsync(api);
            await using (app)
            {
                await app.GetRequiredService<AppState>().StartAsync(Ct);
                await field.TakeOfflineAsync(Assignment, Ct);
                await field.RecordAsync(NewPlace("Swings by the river"), Here, Photo, Ct);

                string one = await RenderAsync<Assignment>(app, new Dictionary<string, object?> { ["Id"] = Assignment });
                one.ShouldNotContain("app.field.");
                one.ShouldNotContain("field.assignment.");
                one.ShouldContain("Parks survey");
                one.ShouldContain("Riverside");
                one.ShouldContain("Photograph places, not people.");
                one.ShouldContain("Record a place");
                one.ShouldContain("Take a photo");
                one.ShouldContain(">Park</option>");
                one.ShouldContain("1 record waiting to send");
                // Its photo waits with it until the record is sent, then follows.
                one.ShouldContain("Waiting on this phone");
                one.ShouldContain("A new place · photo");
                one.ShouldContain("Swings by the river");
                one.ShouldContain("Rejected");
                one.ShouldContain("It's a private garden.");

                // Without a signal, the list is what's on the phone.
                api.Offline = true;
                string list = await RenderAsync<FieldHome>(app, null);
                list.ShouldContain("No signal. These are the assignments on this phone.");
                list.ShouldContain("Parks survey");
                list.ShouldContain("on this phone");
                api.Offline = false;

                string home = await RenderAsync<Home>(app, null);
                home.ShouldContain("You have 1 field assignment.");
            }
        }
    }

    private static async Task<string> RenderAsync<TComponent>(ServiceProvider app, IDictionary<string, object?>? parameters)
        where TComponent : IComponent
    {
        await using HtmlRenderer renderer = new(app, app.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<TComponent>(
                parameters is null ? ParameterView.Empty : ParameterView.FromDictionary(new Dictionary<string, object?>(parameters)));
            await root.QuiescenceTask;
            return WebUtility.HtmlDecode(root.ToHtmlString());
        });
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://app.test/", "https://app.test/");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Notifications.Emails;
using BrightTime.Seed;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Api.Tests;

/// <summary>Push devices, notification preferences and quiet hours, reminders and the inbox, and stopping notification emails from their link, through the API.</summary>
/// <remarks>Admins 45 to 49, one per test.</remarks>
[Collection(ApiDatabase.Name)]
public sealed class NotificationApiTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    private string Admin(int index) => $"admin@{api.Data.Organisations.OrderBy(o => o.Slug, StringComparer.Ordinal).ElementAt(index).Slug}.example.org";

    private async Task<HttpClient> SignedInAsync(string email)
    {
        string password = await api.SetPasswordAsync(email);
        TokenPair tokens = await api.SignInAsync(email, password);
        return ApiFixture.WithBearer(api.Client(), tokens.AccessToken);
    }

    [Fact]
    public async Task A_device_is_kept_encrypted_and_a_handed_down_phone_changes_hands()
    {
        RequireDatabase();
        using HttpClient first = await SignedInAsync(Admin(45));
        using HttpClient second = await SignedInAsync(Admin(46));
        string token = "fcm-" + Guid.NewGuid().ToString("N") + "-CaseMatters";

        HttpResponseMessage made = await first.PostAsJsonAsync("api/v1/devices", new { platform = "android", token, appVersion = "1.0.0", osVersion = "15", locale = "es" }, Ct);
        made.StatusCode.ShouldBe(HttpStatusCode.Created);
        Guid device = (await made.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();

        // Neither the token nor any recognisable part of it is in the table.
        string sealedHex = await api.ScalarAsync<string>("select encode(token_enc, 'hex') from notify.push_device where id = @d", ("d", device));
        sealedHex.ShouldNotContain(Convert.ToHexStringLower(Encoding.UTF8.GetBytes("CaseMatters")));
        (await api.ScalarAsync<int>("select length(token_hash) from notify.push_device where id = @d", ("d", device))).ShouldBe(32);

        // The phone passes to someone else, who signs in on it: it is theirs now.
        HttpResponseMessage taken = await second.PostAsJsonAsync("api/v1/devices", new { platform = "android", token }, Ct);
        taken.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await taken.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid().ShouldBe(device);
        (await first.DeleteAsync(new Uri($"api/v1/devices/{device}", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await second.DeleteAsync(new Uri($"api/v1/devices/{device}", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        HttpResponseMessage bad = await first.PostAsJsonAsync("api/v1/devices", new { platform = "pager", token = "x" }, Ct);
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await bad.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:devices.platform");
    }

    [Fact]
    public async Task A_notification_email_is_stopped_from_its_link_with_nobody_signed_in()
    {
        RequireDatabase();
        string email = await api.NewAdultAsync("unsubscribe");
        Guid user = await api.RegisteredIdAsync(email);
        using HttpClient me = await SignedInAsync(email);
        (await me.PutAsJsonAsync("api/v1/me/notification-preferences", new
        {
            choices = new[]
            {
                new { kind = "session_reminder", channel = "email", enabled = true },
                new { kind = "new_message", channel = "email", enabled = true },
            },
        }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        string token;
        await using (AsyncServiceScope scope = api.Factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(api.Data.TenantId), TimeZoneInfo.Utc, Locale.English);
            token = await scope.ServiceProvider.GetRequiredService<EmailUnsubscribe>().TokenAsync(user, "session_reminder", Ct);
        }

        Task<string> EmailChoicesAsync() => api.ScalarAsync<string>(
            "select string_agg(notification_kind || '=' || is_enabled::text, ',' order by notification_kind) from notify.preference where user_id = @u and channel = 'email' and notification_kind in ('new_message', 'session_reminder')",
            ("u", user));

        // A mail provider's one-click: anonymous, the body RFC 8058 gives.
        using HttpClient provider = api.Client();
        string address = "api/v1/email/unsubscribe?t=" + Uri.EscapeDataString(token);
        (await provider.GetAsync(new Uri(address, UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed, "opening the link changes nothing");
        (await EmailChoicesAsync()).ShouldBe("new_message=true,session_reminder=true");

        using FormUrlEncodedContent oneClick = new([new("List-Unsubscribe", "One-Click")]);
        (await provider.PostAsync(new Uri(address, UriKind.Relative), oneClick, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await EmailChoicesAsync()).ShouldBe("new_message=true,session_reminder=false", "that kind only");

        // Again is the same; a link altered or made up stops nothing.
        using FormUrlEncodedContent again = new([new("List-Unsubscribe", "One-Click")]);
        (await provider.PostAsync(new Uri(address, UriKind.Relative), again, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string other = token.Replace("session_reminder", "new_message", StringComparison.Ordinal);
        using FormUrlEncodedContent forged = new([new("List-Unsubscribe", "One-Click")]);
        (await provider.PostAsync(new Uri("api/v1/email/unsubscribe?t=" + Uri.EscapeDataString(other), UriKind.Relative), forged, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await EmailChoicesAsync()).ShouldBe("new_message=true,session_reminder=false");
    }

    [Fact]
    public async Task Preferences_default_to_on_but_email_and_hold_one_quiet_window()
    {
        RequireDatabase();
        using HttpClient me = await SignedInAsync(Admin(47));

        JsonElement defaults = await me.GetFromJsonAsync<JsonElement>("api/v1/me/notification-preferences", Ct);
        defaults.GetProperty("quietFrom").ValueKind.ShouldBe(JsonValueKind.Null);
        defaults.GetProperty("held").ValueKind.ShouldBe(JsonValueKind.Null, "an adult can be sent everything (D193)");
        defaults.GetProperty("dailyEmail").GetBoolean().ShouldBeFalse("email comes as each happens until chosen otherwise (D195)");
        // Everything on but email, which waits to be chosen (D190).
        defaults.GetProperty("choices").EnumerateArray().ShouldAllBe(c => c.GetProperty("enabled").GetBoolean() == (c.GetProperty("channel").GetString() != "email"));

        HttpResponseMessage set = await me.PutAsJsonAsync("api/v1/me/notification-preferences", new
        {
            quietFrom = "21:30",
            quietTo = "07:00",
            choices = new[] { new { kind = "deadline_reminder", channel = "push", enabled = false } },
            dailyEmail = true,
        }, Ct);
        set.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonElement mine = await me.GetFromJsonAsync<JsonElement>("api/v1/me/notification-preferences", Ct);
        mine.GetProperty("quietFrom").GetString().ShouldBe("21:30");
        mine.GetProperty("quietTo").GetString().ShouldBe("07:00");
        mine.GetProperty("dailyEmail").GetBoolean().ShouldBeTrue();
        mine.GetProperty("choices").EnumerateArray()
            .Single(c => c.GetProperty("kind").GetString() == "deadline_reminder" && c.GetProperty("channel").GetString() == "push")
            .GetProperty("enabled").GetBoolean().ShouldBeFalse();
        mine.GetProperty("choices").EnumerateArray().Where(c => c.GetProperty("channel").GetString() == "email")
            .ShouldAllBe(c => !c.GetProperty("enabled").GetBoolean(), "saving other choices doesn't choose email");

        // A save that doesn't say keeps it, as an app from before D195 sends.
        (await me.PutAsJsonAsync("api/v1/me/notification-preferences", new { quietFrom = "21:30", quietTo = "07:00" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await me.GetFromJsonAsync<JsonElement>("api/v1/me/notification-preferences", Ct)).GetProperty("dailyEmail").GetBoolean().ShouldBeTrue();

        HttpResponseMessage half = await me.PutAsJsonAsync("api/v1/me/notification-preferences", new { quietFrom = "21:30" }, Ct);
        half.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await half.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:preferences.quiet_hours");

        HttpResponseMessage sms = await me.PutAsJsonAsync("api/v1/me/notification-preferences",
            new { choices = new[] { new { kind = "deadline_reminder", channel = "sms", enabled = true } } }, Ct);
        sms.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await me.GetFromJsonAsync<JsonElement>("api/v1/me/notifications", Ct)).GetArrayLength().ShouldBe(0);

        // The inbox comes back in words, in the language asked for, worded as the push was.
        Guid user = await api.ScalarAsync<Guid>("select id from identity.app_user where normalized_email = upper(@e)", ("e", Admin(47)));
        await api.ExecuteAsync(
            """
            insert into notify.notification (id, tenant_id, user_id, notification_kind, title, deep_link, payload)
            select gen_random_uuid(), tenant_id, id, 'session_reminder', 'notify.reminder.session', '/listings/x',
                   '{"args": {"listing": "Robotics", "at": "2026-10-21T20:00:00Z"}}'
              from identity.app_user where id = @u
            """, ("u", user));
        JsonElement item = (await me.GetFromJsonAsync<JsonElement>("api/v1/me/notifications?locale=es", Ct)).EnumerateArray().Single();
        item.GetProperty("title").GetString().ShouldBe("Empieza pronto");
        string body = item.GetProperty("body").GetString()!;
        body.ShouldStartWith("⁨Robotics⁩ empieza el ");
        body.ShouldContain("16:00"); // 20:00 UTC in the tenant's zone, New York.
    }

    [Fact]
    public async Task A_reminder_is_booked_for_the_moment_it_is_due()
    {
        RequireDatabase();
        using HttpClient me = await SignedInAsync(Admin(48));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        // The listing's next meeting, not just one of them, is two days off: a listing that also
        // meets within the hour would have its reminder already past, and be refused.
        Guid listing = await api.ScalarAsync<Guid>(
            """
            select o.listing_id from opportunity.listing_occurrence o
            join opportunity.listing l on l.id = o.listing_id and l.status = 'published'
            where o.starts_at > now() and not o.is_cancelled
            group by o.listing_id
            having min(o.starts_at) > now() + interval '2 days'
            order by min(o.starts_at), o.listing_id limit 1
            """);

        HttpResponseMessage made = await me.PostAsJsonAsync("api/v1/me/reminders", new { listingId = listing, anchor = "next_session", leadMinutes = 60 }, Ct);
        made.StatusCode.ShouldBe(HttpStatusCode.Created);
        JsonElement reminder = await made.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Guid id = reminder.GetProperty("id").GetGuid();
        reminder.GetProperty("remindAt").GetDateTimeOffset().ShouldBeGreaterThan(now);

        (await api.ScalarAsync<long>("select count(*) from platform.job where unique_key = @k and state = 'ready' and run_after = @at",
            ("k", $"opportunities.reminder_due:{id:N}"), ("at", reminder.GetProperty("remindAt").GetDateTimeOffset()))).ShouldBe(1);
        (await me.GetFromJsonAsync<JsonElement>("api/v1/me/reminders", Ct)).EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ShouldContain(id);

        (await me.DeleteAsync(new Uri($"api/v1/me/reminders/{id}", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await me.GetFromJsonAsync<JsonElement>("api/v1/me/reminders", Ct)).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task A_reminder_that_could_never_fire_is_refused()
    {
        RequireDatabase();
        using HttpClient me = await SignedInAsync(Admin(49));
        SeedListing withoutDeadline = api.Data.Listings.First(l => l.Status == "published" && l.Deadlines.Count == 0
            && api.Data.Organisations.Single(o => o.Id == l.OrgId).Status == "approved");

        HttpResponseMessage nothing = await me.PostAsJsonAsync("api/v1/me/reminders", new { listingId = withoutDeadline.Id, anchor = "deadline", leadMinutes = 60 }, Ct);
        nothing.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await nothing.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:reminders.nothing_ahead");

        Guid soon = await api.ScalarAsync<Guid>(
            """
            select o.listing_id from opportunity.listing_occurrence o
            join opportunity.listing l on l.id = o.listing_id and l.status = 'published'
            where o.starts_at between now() + interval '1 hour' and now() + interval '5 days' and not o.is_cancelled
            order by o.starts_at limit 1
            """);
        HttpResponseMessage late = await me.PostAsJsonAsync("api/v1/me/reminders", new { listingId = soon, anchor = "next_session", leadMinutes = 43_200 }, Ct);
        late.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await late.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("type").GetString().ShouldBe("urn:brighttime:problem:reminders.too_late");
    }
}

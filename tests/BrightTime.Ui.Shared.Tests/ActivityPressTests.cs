using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Pages;
using BrightTime.Ui.Shared.Platform;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using A = BrightTime.Ui.Shared.Tests.ApplyScreenTests;
using M = BrightTime.Ui.Shared.Tests.MessageScreenTests;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// The app's day-to-day screens pressed (D200): a reply and a report in a conversation, the inbox,
/// saved activities, the schedule's calendar, the feed's next page, a group's posts, and a
/// listing's buttons. Each button sends what its route expects and the screen says what came back;
/// a refusal is said beside the button, and what was typed or chosen stays.
/// </summary>
public sealed class ActivityPressTests : ScreenPressTests
{
    private const string TooMany = "Too many tries. Wait a minute, then try again.";

    private static HttpResponseMessage Refused() => FakeApi.Problem(HttpStatusCode.TooManyRequests, "rate_limited");

    // A conversation.

    private const string Reply = "e1000000-0000-0000-0000-000000000009";

    private static FakeApi Conversation() => SignedIn().Json(HttpMethod.Get, $"conversations/{M.Talk}",
        M.Thread(M.Talk, "org_to_family", readByOrganisation: false, """["guardian","staff"]""", M.WithYoungPerson));

    private static string Message(string state, string heldFor = "null") => $$"""
        {"id":"{{Reply}}","fromMe":true,"senderRole":"guardian","body":"Call me on 555 0100","state":"{{state}}","sentAt":"2026-11-02T10:00:00Z","heldFor":{{heldFor}}}
        """;

    private async Task<IRenderedComponent<MessageThread>> ThreadAsync(FakeApi api)
    {
        await StartAsync(api);
        IRenderedComponent<MessageThread> screen = Render<MessageThread>(p => p.Add(c => c.Id, Guid.Parse(M.Talk)));
        screen.WaitForAssertion(() => screen.Find("#reply"));
        return screen;
    }

    [Fact]
    public async Task A_reply_sends_what_was_typed_and_a_held_one_says_why()
    {
        using FakeApi api = Conversation().Json(HttpMethod.Post, $"conversations/{M.Talk}/messages", Message("held", """["phone"]"""));
        IRenderedComponent<MessageThread> screen = await ThreadAsync(api);
        Button(screen, "Send").HasAttribute("disabled").ShouldBeTrue("nothing written yet");

        await screen.Find("#reply").InputAsync(new ChangeEventArgs { Value = "Call me on 555 0100" });
        await Button(screen, "Send").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe(
            "Held for a moderator because it seems to share a phone number. Only you can see it. To send it now, write it again without that."));
        using (JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, $"conversations/{M.Talk}/messages").ShouldHaveSingleItem().Body))
        {
            body.RootElement.GetProperty("body").GetString().ShouldBe("Call me on 555 0100");
        }

        screen.Find("#reply").GetAttribute("value").ShouldBe("", "a sent message leaves the box empty");
        Shown(screen).ShouldContain("Call me on 555 0100", Case.Sensitive, "the held message shows to its author");
    }

    [Fact]
    public async Task A_refused_reply_is_said_beside_send_and_keeps_the_words()
    {
        bool refuse = true;
        using FakeApi api = Conversation().On(HttpMethod.Post, $"conversations/{M.Talk}/messages",
            _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.Created, Message("sent")));
        IRenderedComponent<MessageThread> screen = await ThreadAsync(api);

        await screen.Find("#reply").InputAsync(new ChangeEventArgs { Value = "Call me on 555 0100" });
        await Button(screen, "Send").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe(TooMany));
        screen.Find("[role=alert]").QuerySelector("button").ShouldBeNull("a send isn't retried by reloading the thread");
        screen.Find("#reply").GetAttribute("value").ShouldBe("Call me on 555 0100");

        refuse = false;
        await Button(screen, "Send").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Sent."));
        screen.FindAll("[role=alert]").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_report_sends_the_message_the_reason_and_the_words_and_a_refusal_keeps_them()
    {
        bool refuse = true;
        using FakeApi api = Conversation().On(HttpMethod.Post, "reports",
            _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.Created, """{"id":"4e4e0000-0000-0000-0000-0000000004e4","reason":"harassment","severity":"standard"}"""));
        IRenderedComponent<MessageThread> screen = await ThreadAsync(api);
        const string Staff = "e1000000-0000-0000-0000-000000000001";

        await screen.FindAll("button").First(b => b.TextContent.Trim() == "Report").ClickAsync(new MouseEventArgs());
        Button(screen, "Send report").HasAttribute("disabled").ShouldBeTrue("no reason chosen yet");
        await screen.Find("input[type=radio][value=harassment]").ChangeAsync(new ChangeEventArgs { Value = "harassment" });
        await screen.Find($"#report-details-{Guid.Parse(Staff):N}").InputAsync(new ChangeEventArgs { Value = "Said unkind things." });
        await Button(screen, "Send report").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find(".report-form [role=alert]").TextContent.Trim().ShouldBe(TooMany));
        screen.Find($"#report-details-{Guid.Parse(Staff):N}").GetAttribute("value").ShouldBe("Said unkind things.");
        Button(screen, "Send report").HasAttribute("disabled").ShouldBeFalse("the reason is still chosen");

        refuse = false;
        await Button(screen, "Send report").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe(
            "Thanks for telling us. A moderator from the county will look at it. The message stays until they decide."));
        Shown(screen).ShouldContain("You reported this message.");
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "reports")[^1].Body);
        body.RootElement.GetProperty("targetKind").GetString().ShouldBe("message");
        body.RootElement.GetProperty("targetId").GetString().ShouldBe(Staff);
        body.RootElement.GetProperty("reason").GetString().ShouldBe("harassment");
        body.RootElement.GetProperty("details").GetString().ShouldBe("Said unkind things.");
    }

    // The inbox.

    private const string Unread = "1b1b0000-0000-0000-0000-0000000001b1";
    private const string Outside = "1b1b0000-0000-0000-0000-0000000001b2";

    private const string Inbox = $$"""
        [{"id":"{{Unread}}","kind":"message.new","title":"New message","body":"Kettle Rowing wrote to you.","deepLink":"/messages/{{M.Talk}}","createdAt":"2026-11-02T10:00:00Z","isRead":false},
         {"id":"{{Outside}}","kind":"message.new","title":"Elsewhere","body":"A link out of the app.","deepLink":"//example.com/x","createdAt":"2026-11-01T10:00:00Z","isRead":true}]
        """;

    [Fact]
    public async Task Opening_an_unread_item_marks_it_read_and_follows_only_a_link_inside_the_app()
    {
        Phone phone = new();
        Services.AddSingleton<IPushRegistrar>(phone);
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "me/notifications", Inbox)
            .Json(HttpMethod.Post, $"me/notifications/{Unread}/read", "", HttpStatusCode.NoContent)
            .Json(HttpMethod.Post, "devices", """{"id":"d0d00000-0000-0000-0000-0000000000d0","platform":"android"}""", HttpStatusCode.Created);
        await StartAsync(api);
        IRenderedComponent<Notifications> screen = Render<Notifications>();

        screen.WaitForAssertion(() => api.SentTo(HttpMethod.Post, "devices").ShouldHaveSingleItem());
        using (JsonDocument device = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "devices")[0].Body))
        {
            device.RootElement.GetProperty("platform").GetString().ShouldBe("android");
            device.RootElement.GetProperty("token").GetString().ShouldBe("push-token-1");
        }

        await screen.FindAll("button.inbox-item")[0].ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Address.ShouldBe($"/messages/{M.Talk}"));
        api.SentTo(HttpMethod.Post, $"me/notifications/{Unread}/read").ShouldHaveSingleItem();
        screen.FindAll("ul.inbox > li")[0].ClassName.ShouldBe("read");

        await screen.FindAll("button.inbox-item")[1].ClickAsync(new MouseEventArgs());

        Address.ShouldBe($"/messages/{M.Talk}", "a link that leaves the app isn't followed");
        api.Sent.Count(s => s.Path.EndsWith("/read", StringComparison.Ordinal)).ShouldBe(1, "a read item isn't marked again");
    }

    [Fact]
    public async Task The_phone_is_not_asked_for_pushes_without_consent()
    {
        Phone phone = new();
        Services.AddSingleton<IPushRegistrar>(phone);
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "me/capabilities", FakeApi.Capabilities.Replace("\"hasAccountConsent\":true", "\"hasAccountConsent\":false", StringComparison.Ordinal))
            .Json(HttpMethod.Get, "me/notifications", Inbox);
        await StartAsync(api);
        IRenderedComponent<Notifications> screen = Render<Notifications>();

        screen.WaitForAssertion(() => screen.FindAll("button.inbox-item").Count.ShouldBe(2));
        phone.Asked.ShouldBe(0);
        api.SentTo(HttpMethod.Post, "devices").ShouldBeEmpty();
    }

    // Saved activities and the feed.

    private const string Robotics = "5e1d0000-0000-0000-0000-000000000001";
    private const string Swim = "5e1d0000-0000-0000-0000-000000000002";

    private static string Summary(string id, string slug, string title) => $$"""
        {"id":"{{id}}","slug":"{{slug}}","kind":"program","title":"{{title}}","summary":"Come along.",
         "organisation":{"id":"5e1d0000-0000-0000-0000-0000000000aa","slug":"kettle-library","name":"Kettle Library"},
         "cost":{"isFree":true,"fromCents":null},"nextStartAt":null,"nextDeadlineAt":null,"distanceMetres":null,"why":[]}
        """;

    [Fact]
    public async Task Removing_a_saved_activity_takes_it_off_and_a_refusal_is_said_beside_it()
    {
        bool refuse = true;
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "me/saved-items", $$"""
                [{"listing":{{Summary(Robotics, "robotics-club", "Robotics Club")}},"note":null,"savedAt":"2026-11-02T10:00:00Z"},
                 {"listing":{{Summary(Swim, "swim-club", "Swim Club")}},"note":null,"savedAt":"2026-11-01T10:00:00Z"}]
                """)
            .On(HttpMethod.Delete, $"me/saved-items/{Robotics}", _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.NoContent));
        await StartAsync(api);
        IRenderedComponent<Saved> screen = Render<Saved>();
        screen.WaitForAssertion(() => screen.FindAll(".saved-item").Count.ShouldBe(2));

        await screen.FindAll(".saved-item")[0].QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.FindAll(".saved-item")[0].QuerySelector("[role=alert]")!.TextContent.Trim().ShouldBe(TooMany));
        screen.FindAll("[role=alert]").ShouldHaveSingleItem("beside the one it was for, not the page's reload (found here, D200)");
        screen.FindAll(".saved-item").Count.ShouldBe(2);

        refuse = false;
        await screen.FindAll(".saved-item")[0].QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.FindAll(".saved-item").ShouldHaveSingleItem().TextContent.ShouldContain("Swim Club"));
        screen.FindAll("[role=alert]").ShouldBeEmpty("a refusal went once the remove worked");
        string kept = (await Services.GetRequiredService<IOfflineStore>().LoadAsync(Saved.CacheKey)).ShouldNotBeNull();
        kept.ShouldNotContain(Robotics, Case.Sensitive, "the copy kept for offline follows");
    }

    private static string Feed(string id, string slug, string title, string? next) =>
        $$"""{"items":[{{Summary(id, slug, title)}}],"nextCursor":{{(next is null ? "null" : $"\"{next}\"")}},"notices":[]}""";

    [Fact]
    public async Task More_adds_the_next_page_and_a_refusal_is_said_beside_it_until_one_works()
    {
        bool refuse = true;
        using FakeApi api = SignedIn().On(HttpMethod.Get, "me/feed", request =>
            request.RequestUri!.Query != "?cursor=c2" ? FakeApi.Respond(HttpStatusCode.OK, Feed(Robotics, "robotics-club", "Robotics Club", "c2"))
            : refuse ? Refused()
            : FakeApi.Respond(HttpStatusCode.OK, Feed(Swim, "swim-club", "Swim Club", null)));
        await StartAsync(api);
        IRenderedComponent<Home> screen = Render<Home>();
        screen.WaitForAssertion(() => screen.Find("button.more"));

        await screen.Find("button.more").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("button.more").PreviousElementSibling!.TextContent.Trim().ShouldBe(TooMany));
        screen.FindAll("[role=alert]").ShouldHaveSingleItem().QuerySelector("button").ShouldBeNull(
            "the page's own notice reloaded from the first page (found here, D200)");
        Shown(screen).ShouldContain("Robotics Club");

        refuse = false;
        await screen.Find("button.more").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Shown(screen).ShouldContain("Swim Club"));
        Shown(screen).ShouldContain("Robotics Club");
        screen.FindAll("[role=alert]").ShouldBeEmpty("and it went once More worked");
        screen.FindAll("button.more").ShouldBeEmpty("there's nothing after the last page");
        api.SentTo(HttpMethod.Get, "me/feed").Select(s => s.Query).ShouldBe(new[] { "", "?cursor=c2", "?cursor=c2" });
    }

    // The schedule.

    [Fact]
    public async Task The_calendar_goes_to_the_share_sheet_and_a_refusal_is_said_beside_its_button()
    {
        bool refuse = true;
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Get, "me/schedule", ScheduleScreenTests.Household)
            .On(HttpMethod.Get, "me/schedule/calendar", _ =>
            {
                if (refuse)
                {
                    return Refused();
                }

                HttpResponseMessage file = FakeApi.Respond(HttpStatusCode.OK, "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n", "text/calendar");
                file.Content!.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "brighttime-schedule.ics" };
                return file;
            });
        await StartAsync(api);
        IRenderedComponent<Schedule> screen = Render<Schedule>();
        screen.WaitForAssertion(() => Button(screen, "Add to your calendar"));

        await Button(screen, "Add to your calendar").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("section[aria-labelledby=calendar] [role=alert]").TextContent.Trim().ShouldBe(TooMany));
        MemoryFileShare files = (MemoryFileShare)Services.GetRequiredService<IFileShare>();
        files.Shared.ShouldBeEmpty();

        refuse = false;
        await Button(screen, "Add to your calendar").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.visually-hidden[role=status]").TextContent.ShouldBe("Your calendar file is ready."));
        (string title, DownloadedFile shared) = files.Shared.ShouldHaveSingleItem();
        title.ShouldBe("Add to your calendar");
        shared.FileName.ShouldBe("brighttime-schedule.ics");
        screen.FindAll("[role=alert]").ShouldBeEmpty();
    }

    // A group.

    private const string Group = "5a5a0000-0000-0000-0000-0000000005a5";
    private const string Theirs = "9a9a0000-0000-0000-0000-000000000001";
    private const string Mine = "9a9a0000-0000-0000-0000-000000000002";
    private const string Sent = "9a9a0000-0000-0000-0000-000000000003";

    private const string GroupJson = $$"""
        {"id":"{{Group}}","orgId":"{{M.Org}}","orgName":"Kettle Rowing","listingId":null,"name":"Rowing crew","description":null,"status":"active",
         "isMember":true,"canPost":true,
         "members":[{"role":"youth","name":"Bea","joinedAt":"2026-10-01T10:00:00Z","isMe":false},
                    {"role":"youth","name":null,"joinedAt":"2026-10-01T10:00:00Z","isMe":true},
                    {"role":"staff","name":null,"joinedAt":"2026-10-01T10:00:00Z","isMe":false}],
         "posts":[{"id":"{{Mine}}","fromMe":true,"authorRole":"youth","authorName":null,"body":"Text me","state":"held","at":"2026-11-02T10:00:00Z","heldFor":["phone"],"replies":[]},
                  {"id":"{{Theirs}}","fromMe":false,"authorRole":"youth","authorName":"Bea","body":"Who's rowing Saturday?","state":"published","at":"2026-11-01T10:00:00Z","heldFor":null,"replies":[]}]}
        """;

    private static string Post(string state, string heldFor = "null") => $$"""
        {"id":"{{Sent}}","fromMe":true,"authorRole":"youth","authorName":null,"body":"See you there","state":"{{state}}","at":"2026-11-02T11:00:00Z","heldFor":{{heldFor}},"replies":[]}
        """;

    private async Task<IRenderedComponent<SpaceFeed>> GroupAsync(FakeApi api)
    {
        await StartAsync(api.Json(HttpMethod.Get, $"spaces/{Group}", GroupJson).Json(HttpMethod.Get, $"spaces/{Group}/challenges", "[]"));
        IRenderedComponent<SpaceFeed> screen = Render<SpaceFeed>(p => p.Add(c => c.Id, Guid.Parse(Group)));
        screen.WaitForAssertion(() => screen.Find("#new-post"));
        return screen;
    }

    [Fact]
    public async Task A_post_and_a_reply_send_what_was_typed_and_the_group_is_read_again()
    {
        using FakeApi api = SignedIn("youth").On(HttpMethod.Post, $"spaces/{Group}/posts", request =>
            request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("\"replyTo\":null", StringComparison.Ordinal)
                ? FakeApi.Respond(HttpStatusCode.Created, Post("published"))
                : FakeApi.Respond(HttpStatusCode.Created, Post("held", """["link"]""")));
        IRenderedComponent<SpaceFeed> screen = await GroupAsync(api);

        await screen.Find("#new-post").InputAsync(new ChangeEventArgs { Value = "See you there" });
        await Button(screen, "Post").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Posted."));
        screen.Find("#new-post").GetAttribute("value").ShouldBe("");
        api.SentTo(HttpMethod.Get, $"spaces/{Group}").Count.ShouldBe(2, "the group is read again to show the post where it goes");

        await Button(screen, "Reply").ClickAsync(new MouseEventArgs());
        await screen.Find($"#reply-{Guid.Parse(Theirs):N}").InputAsync(new ChangeEventArgs { Value = "Me too, see www.example.com" });
        await Button(screen, "Send reply").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe(
            "Held for a moderator because it seems to share a link. Only you can see it. To send it now, write it again without that."));
        IReadOnlyList<SentRequest> posts = api.SentTo(HttpMethod.Post, $"spaces/{Group}/posts");
        posts.Count.ShouldBe(2);
        using (JsonDocument first = JsonDocument.Parse(posts[0].Body))
        {
            first.RootElement.GetProperty("body").GetString().ShouldBe("See you there");
            first.RootElement.GetProperty("replyTo").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        using JsonDocument reply = JsonDocument.Parse(posts[1].Body);
        reply.RootElement.GetProperty("body").GetString().ShouldBe("Me too, see www.example.com");
        reply.RootElement.GetProperty("replyTo").GetString().ShouldBe(Theirs);
        screen.FindAll($"#reply-{Guid.Parse(Theirs):N}").ShouldBeEmpty("the reply box closes once it's sent");
    }

    [Fact]
    public async Task A_refused_post_is_said_beside_post_and_keeps_the_words()
    {
        bool refuse = true;
        using FakeApi api = SignedIn("youth").On(HttpMethod.Post, $"spaces/{Group}/posts",
            _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.Created, Post("published")));
        IRenderedComponent<SpaceFeed> screen = await GroupAsync(api);

        await screen.Find("#new-post").InputAsync(new ChangeEventArgs { Value = "See you there" });
        await Button(screen, "Post").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("[role=alert]").TextContent.Trim().ShouldBe(TooMany));
        screen.Find("[role=alert]").QuerySelector("button").ShouldBeNull();
        screen.Find("#new-post").GetAttribute("value").ShouldBe("See you there");

        refuse = false;
        await Button(screen, "Post").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Posted."));
        screen.FindAll("[role=alert]").ShouldBeEmpty();
    }

    [Fact]
    public async Task Taking_down_ones_own_post_and_a_refusal_is_said_beside_its_button()
    {
        bool refuse = true;
        using FakeApi api = SignedIn("youth").On(HttpMethod.Delete, $"spaces/{Group}/posts/{Mine}",
            _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.NoContent));
        IRenderedComponent<SpaceFeed> screen = await GroupAsync(api);

        await Button(screen, "Take it down").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Button(screen, "Take it down").PreviousElementSibling!.TextContent.Trim().ShouldBe(TooMany));
        screen.FindAll("[role=alert]").ShouldHaveSingleItem().QuerySelector("button").ShouldBeNull(
            "it was said far up the feed, with a retry that only reloaded (found here, D200)");

        refuse = false;
        await Button(screen, "Take it down").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe("Taken down."));
        screen.FindAll("[role=alert]").ShouldBeEmpty();
        api.SentTo(HttpMethod.Delete, $"spaces/{Group}/posts/{Mine}").Count.ShouldBe(2);
        api.SentTo(HttpMethod.Get, $"spaces/{Group}").Count.ShouldBe(2, "read again once it's down");
    }

    [Fact]
    public async Task A_report_sends_the_post_and_the_reason_and_a_refusal_keeps_them()
    {
        bool refuse = true;
        using FakeApi api = SignedIn("youth").On(HttpMethod.Post, "reports",
            _ => refuse ? Refused() : FakeApi.Respond(HttpStatusCode.Created, """{"id":"4e4e0000-0000-0000-0000-0000000004e4","reason":"spam","severity":"standard"}"""));
        IRenderedComponent<SpaceFeed> screen = await GroupAsync(api);

        await Button(screen, "Report").ClickAsync(new MouseEventArgs());
        await screen.Find("input[type=radio][value=spam]").ChangeAsync(new ChangeEventArgs { Value = "spam" });
        await Button(screen, "Send report").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find(".report-form [role=alert]").TextContent.Trim().ShouldBe(TooMany));
        Button(screen, "Send report").HasAttribute("disabled").ShouldBeFalse("the reason is still chosen");

        refuse = false;
        await Button(screen, "Send report").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe(
            "Thanks for telling us. A moderator from the county will look at it. The post stays until they decide."));
        Shown(screen).ShouldContain("You reported this post.");
        using JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Post, "reports")[^1].Body);
        body.RootElement.GetProperty("targetKind").GetString().ShouldBe("post");
        body.RootElement.GetProperty("targetId").GetString().ShouldBe(Theirs);
        body.RootElement.GetProperty("reason").GetString().ShouldBe("spam");
        body.RootElement.GetProperty("details").ValueKind.ShouldBe(JsonValueKind.Null, "nothing written is sent as nothing");
    }

    // A listing.

    private static string RowingCamp() => A.ListingJson("external")
        .Replace("\"externalUrl\":null", "\"externalUrl\":\"https://kettle.example/join\"", StringComparison.Ordinal)
        .Replace("\"upcoming\":[]", "\"upcoming\":[{\"startsAt\":\"2026-12-10T21:00:00Z\",\"endsAt\":\"2026-12-10T22:30:00Z\"}]", StringComparison.Ordinal)
        .Replace("\"deadlines\":[]", "\"deadlines\":[{\"kind\":\"registration\",\"dueAt\":\"2026-12-08T17:00:00Z\",\"label\":null}]", StringComparison.Ordinal);

    private async Task<IRenderedComponent<Listing>> ListingAsync(FakeApi api)
    {
        await StartAsync(api.Json(HttpMethod.Get, "public/listings/rowing-camp", RowingCamp()).Json(HttpMethod.Get, "me/saved-items", "[]"));
        IRenderedComponent<Listing> screen = Render<Listing>(p => p.Add(c => c.Slug, "rowing-camp"));
        screen.WaitForAssertion(() => Button(screen, "Save"));
        return screen;
    }

    [Fact]
    public async Task Save_follows_the_button_and_a_refused_unsave_is_said_with_it_still_saved()
    {
        using FakeApi api = SignedIn()
            .Json(HttpMethod.Put, $"me/saved-items/{A.ListingId}", "", HttpStatusCode.NoContent)
            .On(HttpMethod.Delete, $"me/saved-items/{A.ListingId}", _ => Refused());
        IRenderedComponent<Listing> screen = await ListingAsync(api);

        await Button(screen, "Save").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => Button(screen, "Saved").GetAttribute("aria-pressed").ShouldBe("true"));
        using (JsonDocument body = JsonDocument.Parse(api.SentTo(HttpMethod.Put, $"me/saved-items/{A.ListingId}").ShouldHaveSingleItem().Body))
        {
            body.RootElement.GetProperty("note").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        await Button(screen, "Saved").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe(TooMany));
        Button(screen, "Saved").GetAttribute("aria-pressed").ShouldBe("true", "still saved, as the server has it");
    }

    [Fact]
    public async Task Reminders_say_when_and_share_calendar_and_register_go_to_the_phone()
    {
        ShareSheet sheet = new();
        Browser browser = new();
        Services.AddSingleton<IShareService>(sheet);
        Services.AddSingleton<IExternalLauncher>(browser);
        using FakeApi api = SignedIn().On(HttpMethod.Post, "me/reminders", request =>
        {
            using JsonDocument sent = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            string anchor = sent.RootElement.GetProperty("anchor").GetString()!;
            return anchor == "deadline"
                ? Refused()
                : FakeApi.Respond(HttpStatusCode.Created, $$"""
                    {"id":"2c2c0000-0000-0000-0000-0000000002c2","listingId":"{{A.ListingId}}","anchor":"{{anchor}}","leadMinutes":60,"remindAt":"2026-12-10T20:00:00Z","sent":false}
                    """);
        });
        IRenderedComponent<Listing> screen = await ListingAsync(api);

        await Button(screen, "Remind me an hour before it starts").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldStartWith("We'll remind you on "));
        await Button(screen, "Remind me a day before the deadline").ClickAsync(new MouseEventArgs());

        screen.WaitForAssertion(() => screen.Find("p.notice[role=status]").TextContent.ShouldBe(TooMany));
        IReadOnlyList<SentRequest> reminders = api.SentTo(HttpMethod.Post, "me/reminders");
        using (JsonDocument session = JsonDocument.Parse(reminders[0].Body))
        {
            session.RootElement.GetProperty("listingId").GetString().ShouldBe(A.ListingId);
            session.RootElement.GetProperty("anchor").GetString().ShouldBe("next_session");
            session.RootElement.GetProperty("leadMinutes").GetInt32().ShouldBe(60);
        }

        using (JsonDocument deadline = JsonDocument.Parse(reminders[1].Body))
        {
            deadline.RootElement.GetProperty("anchor").GetString().ShouldBe("deadline");
            deadline.RootElement.GetProperty("leadMinutes").GetInt32().ShouldBe(24 * 60);
        }

        AppEndpoints endpoints = Services.GetRequiredService<AppEndpoints>();
        await Button(screen, "Share").ClickAsync(new MouseEventArgs());
        await Button(screen, "Add these sessions to your calendar").ClickAsync(new MouseEventArgs());
        await Button(screen, "Register").ClickAsync(new MouseEventArgs());

        sheet.Shared.ShouldHaveSingleItem().ShouldBe(("Rowing Camp", endpoints.Listing("rowing-camp")));
        browser.Opened.ShouldBe(new[] { endpoints.Calendar("rowing-camp"), new Uri("https://kettle.example/join") });
    }
}

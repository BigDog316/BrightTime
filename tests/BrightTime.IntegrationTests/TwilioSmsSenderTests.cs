using System.Net;
using System.Text;
using BrightTime.Modules.Notifications.Texts;

namespace BrightTime.IntegrationTests;

/// <summary>
/// Texts (D188) without Twilio: the Messages API as Twilio is asked and what each answer means,
/// its callback signature, the numbers taken, and when a text may go.
/// </summary>
public sealed class TwilioSmsSenderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Made-up ids, put together here so no Twilio-shaped literal sits in the source for a secret
    // scanner to take for real.
    private static readonly string FakeId = new('0', 32);

    private static readonly TwilioOptions Options = new()
    {
        AccountSid = "AC" + FakeId,
        AuthToken = "twilio-auth-token",
        MessagingServiceSid = "MG" + FakeId,
    };

    private sealed class FakeTwilio(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];

        public Exception? Throw { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return Throw is { } e ? throw e : new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static SmsMessage Message() => new("+15185550142", "BrightTime: hello. Reply STOP to stop texts.", new Uri("https://kettle.example/api/v1/webhooks/sms/twilio/status"));

    [Fact]
    public async Task A_text_goes_from_the_messaging_service_with_basic_auth_and_comes_back_with_its_sid()
    {
        using FakeTwilio twilio = new(HttpStatusCode.Created, """{"sid":"SMabc","status":"accepted"}""");
        using HttpClient client = new(twilio);
        SmsSendResult sent = await new TwilioSmsSender(client, Options).SendAsync(Message(), Ct);

        sent.ShouldBe(new SmsSendResult(SmsOutcome.Sent, "SMabc"));
        (HttpRequestMessage request, string body) = twilio.Seen.ShouldHaveSingleItem();
        request.RequestUri.ShouldBe(new Uri($"https://api.twilio.com/2010-04-01/Accounts/{Options.AccountSid}/Messages.json"));
        request.Headers.Authorization!.Scheme.ShouldBe("Basic");
        Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)).ShouldBe(Options.AccountSid + ":" + Options.AuthToken);
        Dictionary<string, string> form = body.Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => WebUtility.UrlDecode(p[1]));
        form["To"].ShouldBe("+15185550142");
        form["MessagingServiceSid"].ShouldBe(Options.MessagingServiceSid);
        form["Body"].ShouldBe(Message().Body);
        form["StatusCallback"].ShouldBe("https://kettle.example/api/v1/webhooks/sms/twilio/status");
        form.ShouldNotContainKey("From");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"code":21610,"message":"Attempt to send to unsubscribed recipient"}""", SmsOutcome.OptedOut, "21610")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":21211,"message":"Invalid 'To' Phone Number"}""", SmsOutcome.Invalid, "21211")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":21614,"message":"'To' number is not a valid mobile number"}""", SmsOutcome.Invalid, "21614")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":21408,"message":"Permission to send an SMS has not been enabled"}""", SmsOutcome.Refused, "21408")]
    [InlineData(HttpStatusCode.Unauthorized, "not json", SmsOutcome.Refused, "401")]
    public async Task Each_refusal_means_what_twilio_says(HttpStatusCode status, string body, SmsOutcome outcome, string code)
    {
        using FakeTwilio twilio = new(status, body);
        using HttpClient client = new(twilio);
        (await new TwilioSmsSender(client, Options).SendAsync(Message(), Ct)).ShouldBe(new SmsSendResult(outcome, ErrorCode: code));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Too_fast_or_failing_is_worth_trying_again(HttpStatusCode status)
    {
        using FakeTwilio twilio = new(status, """{"code":20429}""");
        using HttpClient client = new(twilio);
        await Should.ThrowAsync<SmsUnavailableException>(() => new TwilioSmsSender(client, Options).SendAsync(Message(), Ct));
    }

    [Fact]
    public async Task Out_of_reach_is_worth_trying_again()
    {
        using FakeTwilio twilio = new(HttpStatusCode.OK, "") { Throw = new HttpRequestException("no route") };
        using HttpClient client = new(twilio);
        await Should.ThrowAsync<SmsUnavailableException>(() => new TwilioSmsSender(client, Options).SendAsync(Message(), Ct));
    }

    [Fact]
    public void A_callback_is_believed_only_with_the_signature_for_its_url_and_fields()
    {
        Uri url = new("https://kettle.example/api/v1/webhooks/sms/twilio/inbound");
        KeyValuePair<string, string>[] form = [new("From", "+15185550142"), new("Body", "STOP"), new("OptOutType", "STOP"), new("AccountSid", Options.AccountSid!)];
        string signature = Convert.ToBase64String(TwilioSmsSender.Sign(Options.AuthToken!, url, form));
        using HttpClient client = new();
        TwilioSmsSender sender = new(client, Options);

        sender.IsSignedByProvider(url, form, signature).ShouldBeTrue();
        // The order the fields came in doesn't matter: Twilio signs them by name.
        sender.IsSignedByProvider(url, [.. form.Reverse()], signature).ShouldBeTrue();
        sender.IsSignedByProvider(url, [.. form.Select(f => f.Key == "Body" ? new KeyValuePair<string, string>("Body", "START") : f)], signature).ShouldBeFalse();
        sender.IsSignedByProvider(new Uri("https://other.example/api/v1/webhooks/sms/twilio/inbound"), form, signature).ShouldBeFalse();
        sender.IsSignedByProvider(url, form, null).ShouldBeFalse();
        sender.IsSignedByProvider(url, form, "not base64!").ShouldBeFalse();
        TwilioSmsSender.IsSigned("another-token", url, form, signature).ShouldBeFalse();
        new NoSmsSender().IsSignedByProvider(url, form, signature).ShouldBeFalse();
    }

    [Theory]
    [InlineData("(518) 555-0142", "+15185550142")]
    [InlineData("518.555.0142", "+15185550142")]
    [InlineData("+1 518 555 0142", "+15185550142")]
    [InlineData("15185550142", "+15185550142")]
    [InlineData(" 5185550142 ", "+15185550142")]
    public void A_us_number_is_taken_however_it_is_typed(string typed, string e164)
    {
        UsPhoneNumber.TryNormalise(typed, out string number).ShouldBeTrue();
        number.ShouldBe(e164);
        UsPhoneNumber.Masked(number).ShouldBe("••• ••• 0142");
    }

    [Theory]
    [InlineData("")]
    [InlineData("555-0142")]
    [InlineData("+44 20 7946 0958")]
    [InlineData("(018) 555-0142")]
    [InlineData("(518) 155-0142")]
    [InlineData("518-555-0142 x12")]
    [InlineData("25185550142")]
    [InlineData("518+5550142")]
    public void Anything_else_is_not(string typed) =>
        UsPhoneNumber.TryNormalise(typed, out _).ShouldBeFalse();

    [Theory]
    [InlineData("2026-12-05T14:00:00Z", null, null, "2026-12-05T14:00:00Z")] // 9 am in New York: now
    [InlineData("2026-12-05T11:30:00Z", null, null, "2026-12-05T13:00:00Z")] // 6:30 am: at 8
    [InlineData("2026-12-06T02:30:00Z", null, null, "2026-12-06T13:00:00Z")] // 9:30 pm: at 8 the next morning
    [InlineData("2026-12-05T16:00:00Z", "10:00", "12:00", "2026-12-05T17:00:00Z")] // 11 am, quiet until noon
    [InlineData("2026-12-06T01:00:00Z", "19:00", "09:00", "2026-12-06T14:00:00Z")] // 8 pm, quiet overnight until 9
    [InlineData("2026-12-05T12:00:00Z", "22:00", "08:30", "2026-12-05T13:30:00Z")] // 7 am: at 8, then quiet until 8:30
    [InlineData("2026-03-08T06:30:00Z", null, null, "2026-03-08T12:00:00Z")] // 1:30 am the night the clocks go forward: 8 am EDT
    public void A_text_waits_for_the_day_and_the_persons_quiet_hours(string now, string? quietFrom, string? quietTo, string expected)
    {
        TimeZoneInfo newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        TextWindow.NextAllowed(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture), newYork,
                quietFrom is null ? null : TimeOnly.Parse(quietFrom, System.Globalization.CultureInfo.InvariantCulture),
                quietTo is null ? null : TimeOnly.Parse(quietTo, System.Globalization.CultureInfo.InvariantCulture))
            .ShouldBe(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }
}

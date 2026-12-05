using System.Security.Claims;
using BrightTime.Hosting.Auth;
using BrightTime.Localisation;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Notifications.Texts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Api.Notifications;

public sealed record TextChoiceDto(string? Kind, bool Enabled);

public sealed record TextTermsDto(string Version, string Text, string Hash);

public sealed record TextSettingsResponse(bool Offered, string Eligibility, string? Phone, IReadOnlyList<TextChoiceDto> Choices, TextTermsDto Terms);

public sealed record AddPhoneRequest(string? Phone, string? TermsHash);

public sealed record ConfirmPhoneRequest(string? Phone, string? Code);

public sealed record TextChoicesRequest(IReadOnlyList<TextChoiceDto>? Choices);

public sealed record CodeSentResponse(DateTimeOffset ExpiresAt);

/// <summary>
/// Reminders by text (D188): the person's phone, confirmed by a code texted to it, and which
/// reminders come by text; and Twilio's callbacks, believed only by their signature.
/// </summary>
public static class TextEndpoints
{
    public static RouteGroupBuilder MapTextEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        RouteGroupBuilder me = api.MapGroup("/me/texts").RequireAuthorization();
        me.MapGet("", GetAsync);
        me.MapPut("", SetAsync);
        // A code is a guess away from someone else's phone: limited by address as signing in is,
        // besides the limits per account, per number and per code.
        me.MapPost("/phone", AddAsync).RequireRateLimiting(ApiComposition.SignInLimit);
        me.MapPost("/phone/confirm", ConfirmAsync).RequireRateLimiting(ApiComposition.SignInLimit);
        me.MapDelete("/phone", RemoveAsync);

        // Twilio's callbacks, on the tenant's own host: anonymous, trusted only by signature.
        api.MapPost("/webhooks/sms/twilio/status", StatusAsync).AllowAnonymous().DisableAntiforgery();
        api.MapPost("/webhooks/sms/twilio/inbound", InboundAsync).AllowAnonymous().DisableAntiforgery();
        return api;
    }

    private static async Task<IResult> GetAsync(ClaimsPrincipal user, TextMessages texts, CancellationToken ct) =>
        Results.Ok(Dto(await texts.GetAsync(Actor(user), ct)));

    private static async Task<IResult> SetAsync(TextChoicesRequest body, ClaimsPrincipal user, TextMessages texts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        Result<TextSettings> set = await texts.SetChoicesAsync(Actor(user),
            [.. (body.Choices ?? []).Select(c => new TextChoice(c.Kind ?? string.Empty, c.Enabled))], ct);
        return set.IsSuccess ? Results.Ok(Dto(set.Value)) : ApiProblems.From(set.Error);
    }

    private static async Task<IResult> AddAsync(AddPhoneRequest body, ClaimsPrincipal user, TextMessages texts, Text text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        await text.LoadAsync(ct);
        Result<TextCodeSent> sent = await texts.StartAsync(Actor(user), body.Phone, body.TermsHash, text, ct);
        return sent.IsSuccess ? Results.Accepted(value: new CodeSentResponse(sent.Value.ExpiresAt)) : ApiProblems.From(sent.Error);
    }

    private static async Task<IResult> ConfirmAsync(ConfirmPhoneRequest body, ClaimsPrincipal user, TextMessages texts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        Result<TextSettings> confirmed = await texts.ConfirmAsync(Actor(user), body.Phone, body.Code, ct);
        return confirmed.IsSuccess ? Results.Ok(Dto(confirmed.Value)) : ApiProblems.From(confirmed.Error);
    }

    private static async Task<IResult> RemoveAsync(ClaimsPrincipal user, TextMessages texts, CancellationToken ct) =>
        await texts.RemoveAsync(Actor(user), ct) ? Results.NoContent() : ApiProblems.NotFound("This account has no phone.");

    private static Task<IResult> StatusAsync(HttpRequest request, TextWebhooks webhooks, CancellationToken ct) =>
        CallbackAsync(request, webhooks.StatusAsync, ct);

    private static Task<IResult> InboundAsync(HttpRequest request, TextWebhooks webhooks, CancellationToken ct) =>
        CallbackAsync(request, webhooks.InboundAsync, ct);

    /// <summary>
    /// Reads the callback's form and checks it against the URL Twilio called, as this request
    /// arrived (the forwarded scheme included). An empty reply tells Twilio to send nothing back.
    /// </summary>
    private static async Task<IResult> CallbackAsync(
        HttpRequest request,
        Func<Uri, IReadOnlyList<KeyValuePair<string, string>>, string?, CancellationToken, Task<TextCallbackOutcome>> handle,
        CancellationToken ct)
    {
        if (!request.HasFormContentType || request.ContentLength is null or > TextWebhooks.MaxPayloadBytes)
        {
            return Results.StatusCode(StatusCodes.Status400BadRequest);
        }

        IFormCollection form = await request.ReadFormAsync(ct);
        List<KeyValuePair<string, string>> fields = [.. form.SelectMany(f => f.Value.Select(v => new KeyValuePair<string, string>(f.Key, v ?? "")))];
        Uri url = new($"{request.Scheme}://{request.Host}{request.PathBase}{request.Path}{request.QueryString}");
        TextCallbackOutcome outcome = await handle(url, fields, request.Headers[TwilioSmsSender.SignatureHeader].ToString(), ct);
        return outcome == TextCallbackOutcome.NotVerified
            ? Results.StatusCode(StatusCodes.Status403Forbidden)
            : Results.Text("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response></Response>", "text/xml");
    }

    private static TextSettingsResponse Dto(TextSettings s) => new(
        s.Offered,
        s.Eligibility switch
        {
            TextEligibility.Allowed => "allowed",
            TextEligibility.NeedsGuardian => "needs_guardian",
            _ => "not_for_this_account",
        },
        s.Phone,
        [.. s.Choices.Select(c => new TextChoiceDto(c.Kind, c.Enabled))],
        new TextTermsDto(TextTerms.Version, TextTerms.Text, TextTerms.HashHex));

    private static UserId Actor(ClaimsPrincipal user) =>
        new(user.GetUserId() ?? throw new InvalidOperationException("An authorised request has a user."));
}

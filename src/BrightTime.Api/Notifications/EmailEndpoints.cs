using BrightTime.Modules.Notifications.Emails;

namespace BrightTime.Api.Notifications;

/// <summary>
/// The one-click unsubscribe a notification email's <c>List-Unsubscribe</c> header points at
/// (D190, RFC 8058). A mail provider posts to it, with nobody signed in, when the person presses
/// its unsubscribe button: the link alone says whose email of which kind to stop.
/// </summary>
public static class EmailEndpoints
{
    public static RouteGroupBuilder MapEmailEndpoints(this RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        // The body is "List-Unsubscribe=One-Click", which adds nothing the link doesn't say. A
        // GET does nothing: link checkers and previews fetch addresses in mail.
        api.MapPost("/email/unsubscribe", UnsubscribeAsync).AllowAnonymous().DisableAntiforgery();
        return api;
    }

    private static async Task<IResult> UnsubscribeAsync(HttpRequest request, EmailUnsubscribe unsubscribe, CancellationToken ct) =>
        await unsubscribe.ApplyAsync(request.Query[EmailUnsubscribe.TokenParameter].ToString(), ct) is null
            ? ApiProblems.NotFound("This link doesn't work.")
            : Results.Ok();
}

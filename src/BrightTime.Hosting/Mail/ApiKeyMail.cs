using System.Net;
using BrightTime.Abstractions.Messaging;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Localisation;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Hosting.Mail;

/// <summary>
/// Emails a partner's key's contact that its last day is coming, or has passed (D206), as the
/// night's key sweep booked it: the key's name and public id (never its secret), its last day, and
/// that the county can give it a later one with the key unchanged. Then the key's row records the
/// contact as told, so the next night's booking sends nothing.
/// </summary>
/// <remarks>
/// Worded in the county's language: a partner's own isn't kept. A refused send is retried by the
/// job, since a missed warning means calls refused without notice.
/// </remarks>
public sealed partial class ApiKeyExpiryMailHandler(IApiKeyLetters letters, Text text, IEmailSender email, ILogger<ApiKeyExpiryMailHandler> logger)
    : IJobHandler
{
    public static string JobType => ApiKeyExpiryMail.JobType;

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ApiKeyExpiryMail job = context.ReadPayload<ApiKeyExpiryMail>();
        if (await letters.LetterAsync(job.ClientId, job.LastDay, job.Notice, cancellationToken).ConfigureAwait(false) is not { } letter)
        {
            return;
        }

        await text.LoadAsync(cancellationToken).ConfigureAwait(false);
        DeliveryReceipt sent = await email.SendAsync(Compose(text, letter, job.Notice), cancellationToken).ConfigureAwait(false);
        if (!sent.Accepted)
        {
            LogRefused(logger, context.Job.Id, sent.ErrorCode ?? "unknown");
            throw new InvalidOperationException("The mail server refused a partner's key notice; the job will try again.");
        }

        await letters.MarkToldAsync(job.ClientId, job.LastDay, job.Notice, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The email, every value encoded, the direction set for right-to-left languages.</summary>
    public static EmailMessage Compose(Text t, ApiKeyLetter letter, string notice)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(letter);
        bool lapsed = notice == ApiKeyExpiryMail.Lapsed;
        (string, object)[] args =
        [
            ("name", Text.Name(letter.Name)),
            ("client", letter.ClientId),
            ("date", t.DateShort(letter.LastDay)),
            ("region", Text.Name(letter.Region)),
        ];
        string subject = t.Format(lapsed ? "email.api_key.lapsed.subject" : "email.api_key.expiring.subject", args);
        string intro = t.Format(lapsed ? "email.api_key.lapsed.intro" : "email.api_key.expiring.intro", args);
        string how = t["email.api_key.how"];
        string footer = t.Format("email.api_key.why", args);
        Locale locale = t.Locale;
        string html =
            $"""
             <div lang="{locale.Code}" dir="{locale.Direction}">
             <p>{WebUtility.HtmlEncode(intro)}</p>
             <p>{WebUtility.HtmlEncode(how)}</p>
             <p>{WebUtility.HtmlEncode(footer)}</p>
             </div>
             """;
        return new EmailMessage(letter.To, subject, html, string.Join("\n\n", intro, how, footer), locale);
    }

    [LoggerMessage(EventId = 4371, Level = LogLevel.Warning, Message = "A partner's key notice (job {Job}) was refused by the mail server: {Error}.")]
    private static partial void LogRefused(ILogger logger, Guid job, string error);
}

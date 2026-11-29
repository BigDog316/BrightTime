using System.Net;
using BrightTime.Abstractions.Messaging;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Localisation;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Hosting.Mail;

/// <summary>
/// Emails an adult that their completion of a county course runs out soon or has run out (D136),
/// as Workforce's morning sweep booked it, with a link to take it again.
/// </summary>
/// <remarks>
/// Worded in the county's language, as clearance emails are (D98): an adult's own language isn't
/// kept. A recipient with no adult address, or a refused send, is logged and not retried; the
/// inbox notice was sent either way.
/// </remarks>
public sealed partial class TrainingMailHandler(
    IIdentityQueries identity, ISiteAddress site, Text text, IEmailSender email, ILogger<TrainingMailHandler> logger) : IJobHandler
{
    public static string JobType => TrainingNotice.JobType;

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        TrainingNotice notice = context.ReadPayload<TrainingNotice>();
        IReadOnlyDictionary<Guid, string> addresses = await identity.GetAdultEmailsAsync([notice.UserId], cancellationToken).ConfigureAwait(false);
        if (!addresses.TryGetValue(notice.UserId, out string? to))
        {
            LogNoAddress(logger, context.Job.Id);
            return;
        }

        await text.LoadAsync(cancellationToken).ConfigureAwait(false);
        Uri link = new(await site.BaseUrlAsync(cancellationToken).ConfigureAwait(false), "training/" + Uri.EscapeDataString(notice.CourseSlug));
        DeliveryReceipt sent = await email.SendAsync(Compose(to, text, notice, link), cancellationToken).ConfigureAwait(false);
        if (!sent.Accepted)
        {
            LogRefused(logger, context.Job.Id, sent.ErrorCode ?? "unknown");
        }
    }

    /// <summary>The email, every value encoded, the direction set for right-to-left languages.</summary>
    public static EmailMessage Compose(string to, Text t, TrainingNotice notice, Uri link)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(link);
        (string, object)[] args = [("course", Text.Name(notice.CourseTitle)), ("date", t.DateShort(notice.ExpiresOn))];
        string what = notice.Notice == TrainingNotice.Lapsed ? "lapsed" : "expiring";
        string subject = t.Format("email.training." + what + ".subject", args);
        string[] paragraphs = [t.Format("email.training." + what + ".intro", args), t["email.training." + what + ".next"]];
        string button = t["email.training.button"];
        string footer = t["email.training.why"];

        string plain = string.Join("\n\n", [.. paragraphs, link.AbsoluteUri, footer]);
        Locale locale = t.Locale;
        string html =
            $"""
             <div lang="{locale.Code}" dir="{locale.Direction}">
             {string.Concat(paragraphs.Select(p => $"<p>{WebUtility.HtmlEncode(p)}</p>\n"))}<p><a href="{WebUtility.HtmlEncode(link.AbsoluteUri)}">{WebUtility.HtmlEncode(button)}</a></p>
             <p>{WebUtility.HtmlEncode(footer)}</p>
             </div>
             """;
        return new EmailMessage(to, subject, html, plain, locale);
    }

    [LoggerMessage(EventId = 4313, Level = LogLevel.Information, Message = "Training email {Job}: the recipient has no adult address, so none was sent.")]
    private static partial void LogNoAddress(ILogger logger, Guid job);

    [LoggerMessage(EventId = 4314, Level = LogLevel.Warning, Message = "Training email {Job} was refused by the mail server: {Error}.")]
    private static partial void LogRefused(ILogger logger, Guid job, string error);
}

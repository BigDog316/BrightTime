using System.Net;
using BrightTime.Abstractions.Messaging;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Localisation;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Hosting.Mail;

/// <summary>
/// Emails a household's grown-ups that, nobody in it having used BrightTime for three years, its
/// owner's account will be deleted (D186), as the retention sweep booked it: the owner with a link
/// to keep it, the others with a link to sign in, which keeps it too.
/// </summary>
/// <remarks>
/// Always sent; there's no setting, as for a deletion someone asks for. Worded in the county's
/// language, as clearance emails are (D98). A recipient with no adult address, or a refused send,
/// is logged and not retried; the inbox notice was sent either way.
/// </remarks>
public sealed partial class IdleHouseholdMailHandler(
    IIdentityQueries identity, ISiteAddress site, Text text, IEmailSender email, ILogger<IdleHouseholdMailHandler> logger) : IJobHandler
{
    public static string JobType => IdleHouseholdNotice.JobType;

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        IdleHouseholdNotice notice = context.ReadPayload<IdleHouseholdNotice>();
        IReadOnlyDictionary<Guid, string> addresses = await identity.GetAdultEmailsAsync([notice.UserId], cancellationToken).ConfigureAwait(false);
        if (!addresses.TryGetValue(notice.UserId, out string? to))
        {
            LogNoAddress(logger, context.Job.Id);
            return;
        }

        await text.LoadAsync(cancellationToken).ConfigureAwait(false);
        Uri link = new(await site.BaseUrlAsync(cancellationToken).ConfigureAwait(false), notice.Owner ? "account/delete" : "sign-in");
        DeliveryReceipt sent = await email.SendAsync(Compose(to, text, notice, link), cancellationToken).ConfigureAwait(false);
        if (!sent.Accepted)
        {
            LogRefused(logger, context.Job.Id, sent.ErrorCode ?? "unknown");
        }
    }

    /// <summary>The email, every value encoded, the direction set for right-to-left languages.</summary>
    public static EmailMessage Compose(string to, Text t, IdleHouseholdNotice notice, Uri link)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(link);
        (string, object)[] args = [("date", t.DateShort(notice.DeletedOn))];
        string who = notice.Owner ? "owner" : "member";
        string subject = t.Format("email.idle_household.subject", args);
        string[] paragraphs = [t.Format("email.idle_household." + who + ".intro", args), t.Format("email.idle_household." + who + ".keep", args)];
        string button = t["email.idle_household." + who + ".button"];
        string footer = t["email.idle_household.why"];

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

    [LoggerMessage(EventId = 4361, Level = LogLevel.Information, Message = "Idle household email {Job}: the recipient has no adult address, so none was sent.")]
    private static partial void LogNoAddress(ILogger logger, Guid job);

    [LoggerMessage(EventId = 4362, Level = LogLevel.Warning, Message = "Idle household email {Job} was refused by the mail server: {Error}.")]
    private static partial void LogRefused(ILogger logger, Guid job, string error);
}

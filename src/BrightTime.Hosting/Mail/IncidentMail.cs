using System.Net;
using BrightTime.Abstractions.Messaging;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Localisation;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Integrations.Contracts;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Hosting.Mail;

/// <summary>
/// Emails a district's privacy contact the approved notice of a security incident involving its
/// students' data (D165), then records the district as told. What happened, when it was found,
/// when it happened if known, and the kinds of data, then the notice in the county's own words.
/// </summary>
/// <remarks>
/// A refused send is retried by the job (the deadline matters more than a quiet log); one the
/// district was told of some other way meanwhile sends nothing.
/// </remarks>
public sealed partial class IncidentDistrictMailHandler(IIncidentNotices notices, Text text, IEmailSender email, ILogger<IncidentDistrictMailHandler> logger)
    : IJobHandler
{
    public static string JobType => IncidentDistrictMail.JobType;

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        IncidentDistrictMail job = context.ReadPayload<IncidentDistrictMail>();
        if (await notices.DistrictLetterAsync(job.NoticeId, job.ConnectionId, cancellationToken).ConfigureAwait(false) is not { } letter)
        {
            return;
        }

        await text.LoadAsync(cancellationToken).ConfigureAwait(false);
        DeliveryReceipt sent = await email.SendAsync(Compose(text, letter), cancellationToken).ConfigureAwait(false);
        if (!sent.Accepted)
        {
            LogRefused(logger, context.Job.Id, sent.ErrorCode ?? "unknown");
            throw new InvalidOperationException("The mail server refused a district's incident notice; the job will try again.");
        }

        await notices.MarkDistrictEmailedAsync(job.NoticeId, job.ConnectionId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The email, every value encoded, the direction set for right-to-left languages.</summary>
    public static EmailMessage Compose(Text t, IncidentDistrictLetter letter)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(letter);
        string subject = t.Format("email.incident_district.subject", ("title", letter.Title));
        string greeting = t.Format("email.incident_district.greeting", ("name", letter.ContactName));
        List<string> facts =
        [
            t.Format("email.incident_district.what", ("title", letter.Title)),
            t.Format("email.incident_district.discovered", ("date", t.DateTime(letter.DiscoveredAt))),
        ];
        if (letter.OccurredFrom is not null || letter.OccurredTo is not null)
        {
            string from = letter.OccurredFrom is { } f ? t.DateShort(f) : "?";
            string to = letter.OccurredTo is { } e ? t.DateShort(e) : "?";
            facts.Add(t.Format("email.incident_district.when", ("range", t.Range(from, to))));
        }

        if (letter.DataElements.Count > 0)
        {
            facts.Add(t.Format("email.incident_district.data", ("kinds", string.Join(", ", letter.DataElements.Select(k => t["incidents.element." + k])))));
        }

        facts.Add(t.Format("email.incident_district.connection", ("name", letter.ConnectionName)));
        string footer = t["email.incident_district.why"];
        Locale locale = t.Locale;
        string plain = string.Join("\n\n", greeting, string.Join("\n", facts), letter.Body, footer);
        string html =
            $"""
             <div lang="{locale.Code}" dir="{locale.Direction}">
             <p>{WebUtility.HtmlEncode(greeting)}</p>
             <ul>{string.Concat(facts.Select(f => $"<li>{WebUtility.HtmlEncode(f)}</li>"))}</ul>
             {Paragraphs(letter.Body)}
             <p>{WebUtility.HtmlEncode(footer)}</p>
             </div>
             """;
        return new EmailMessage(letter.To, subject, html, plain, locale);
    }

    /// <summary>The notice's own words, a paragraph for each blank-line break, encoded.</summary>
    internal static string Paragraphs(string body) =>
        string.Concat(body.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => $"<p dir=\"auto\">{WebUtility.HtmlEncode(p).Replace("\n", "<br>", StringComparison.Ordinal)}</p>\n"));

    [LoggerMessage(EventId = 4341, Level = LogLevel.Warning, Message = "A district's incident notice (job {Job}) was refused by the mail server: {Error}.")]
    private static partial void LogRefused(ILogger logger, Guid job, string error);
}

/// <summary>
/// Emails an adult the approved families' notice of a security incident they were sent in the app
/// (D165): its words, and a link to read it there. Young people are told in the app only.
/// </summary>
/// <remarks>A recipient with no adult address, or a refused send, is logged and not retried: the app has it.</remarks>
public sealed partial class IncidentFamilyMailHandler(
    IIncidentNotices notices, IIdentityQueries identity, ISiteAddress site, Text text, IEmailSender email, ILogger<IncidentFamilyMailHandler> logger)
    : IJobHandler
{
    public static string JobType => IncidentFamilyMail.JobType;

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        IncidentFamilyMail job = context.ReadPayload<IncidentFamilyMail>();
        if (await notices.FamilyLetterAsync(job.NoticeId, job.UserId, cancellationToken).ConfigureAwait(false) is not { } letter)
        {
            return;
        }

        IReadOnlyDictionary<Guid, string> addresses = await identity.GetAdultEmailsAsync([job.UserId], cancellationToken).ConfigureAwait(false);
        if (!addresses.TryGetValue(job.UserId, out string? to))
        {
            LogNoAddress(logger, context.Job.Id);
            return;
        }

        await text.LoadAsync(cancellationToken).ConfigureAwait(false);
        Uri link = new(await site.BaseUrlAsync(cancellationToken).ConfigureAwait(false), "account/notices");
        DeliveryReceipt sent = await email.SendAsync(Compose(to, text, letter, link), cancellationToken).ConfigureAwait(false);
        if (!sent.Accepted)
        {
            LogRefused(logger, context.Job.Id, sent.ErrorCode ?? "unknown");
            return;
        }

        await notices.MarkFamilyEmailedAsync(job.NoticeId, job.UserId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The email, every value encoded, the direction set for right-to-left languages.</summary>
    public static EmailMessage Compose(string to, Text t, IncidentFamilyLetter letter, Uri link)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(letter);
        ArgumentNullException.ThrowIfNull(link);
        string subject = t.Format("email.incident_family.subject", ("title", letter.Title));
        string intro = t["email.incident_family.intro"];
        string button = t["email.incident_family.button"];
        string footer = t["email.incident_family.why"];
        Locale locale = t.Locale;
        string plain = string.Join("\n\n", intro, letter.Body, link.AbsoluteUri, footer);
        string html =
            $"""
             <div lang="{locale.Code}" dir="{locale.Direction}">
             <p>{WebUtility.HtmlEncode(intro)}</p>
             {IncidentDistrictMailHandler.Paragraphs(letter.Body)}<p><a href="{WebUtility.HtmlEncode(link.AbsoluteUri)}">{WebUtility.HtmlEncode(button)}</a></p>
             <p>{WebUtility.HtmlEncode(footer)}</p>
             </div>
             """;
        return new EmailMessage(to, subject, html, plain, locale);
    }

    [LoggerMessage(EventId = 4342, Level = LogLevel.Information, Message = "Incident notice email {Job}: the recipient has no adult address, so none was sent.")]
    private static partial void LogNoAddress(ILogger logger, Guid job);

    [LoggerMessage(EventId = 4343, Level = LogLevel.Warning, Message = "Incident notice email {Job} was refused by the mail server: {Error}.")]
    private static partial void LogRefused(ILogger logger, Guid job, string error);
}

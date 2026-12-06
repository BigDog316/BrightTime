using System.Net;
using BrightTime.Abstractions.Messaging;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Localisation;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Notifications.Contracts;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BrightTime.Modules.Notifications.Emails;

/// <summary>The mail server couldn't take an email just now; the job tries again.</summary>
public sealed class NotificationEmailUnavailableException : Exception
{
    public NotificationEmailUnavailableException()
    {
    }

    public NotificationEmailUnavailableException(string message) : base(message)
    {
    }

    public NotificationEmailUnavailableException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// Emails one notification (D190), booked by <see cref="NotificationRequestedHandler"/> when the
/// person chose that kind by email. Everything is checked again when it runs: that they still want
/// it, that the account may have it and has a confirmed address, and that they haven't had
/// <see cref="DailyLimit"/> today.
/// </summary>
/// <remarks>
/// <para>
/// The email says what the push says and no more, in the account's language, with a link to it
/// on the site, why it came, and how to stop that kind. It carries a one-click
/// <c>List-Unsubscribe</c> (RFC 8058) to the API, which mail providers ask of anyone sending in
/// bulk.
/// </para>
/// <para>
/// Not for an account under 13, or one whose guardian's consent isn't in place, as pushes aren't
/// (D31). Sent at most once, as texts are (D188): the delivery row is marked <c>sending</c> first,
/// and goes back to <c>queued</c> when the mail server can't take it now.
/// </para>
/// </remarks>
public sealed partial class NotificationEmailJob(
    NotificationsDbContext db,
    ITenantContext tenant,
    IEmailSender sender,
    IIdentityQueries identity,
    IBlindIndexer index,
    NotificationTextFactory words,
    EmailUnsubscribe unsubscribe,
    ISiteAddress site,
    IClock clock,
    ILogger<NotificationEmailJob> logger) : IJobHandler
{
    public static string JobType => "notify.send_email";

    /// <summary>The most notification emails a person gets in a day; the rest stay in the inbox and on the phone.</summary>
    public const int DailyLimit = 20;

    public const string Provider = "smtp";

    /// <summary>
    /// SMTP answers worth trying again (<c>SmtpStatusCode</c> names): the server busy or short of
    /// room, or not reached at all. Anything else refused the email for good.
    /// </summary>
    private static readonly HashSet<string> TryAgain = new(
        ["GeneralFailure", "ServiceNotAvailable", "MailboxBusy", "LocalErrorInProcessing", "InsufficientStorage", "ClientNotPermitted"],
        StringComparer.Ordinal);

    /// <summary>Whether an SMTP answer (a <c>SmtpStatusCode</c> name) is worth trying again.</summary>
    public static bool IsWorthTryingAgain(string code) => TryAgain.Contains(code);

    /// <summary>The delivery's id, the person and what to say: no address (the worker reads every tenant's jobs).</summary>
    public sealed record Payload(
        Guid DeliveryId,
        Guid UserId,
        string Kind,
        string TitleKey,
        IReadOnlyDictionary<string, string> Arguments,
        string? DeepLink,
        Guid? NotificationId,
        DateTimeOffset? ExpiresAt);

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _ = context.TenantId ?? throw new InvalidOperationException("An email must belong to a tenant.");
        Payload job = context.ReadPayload<Payload>();
        if (job.ExpiresAt is { } expires && expires <= clock.UtcNow)
        {
            return;
        }

        UserId user = new(job.UserId);
        YouthCapabilities can = await identity.GetCapabilitiesAsync(user, cancellationToken).ConfigureAwait(false);
        if (ChannelsHeld.For(can)?.Holds(NotificationChannels.Email) == true
            || await identity.GetNotificationAddressAsync(user, cancellationToken).ConfigureAwait(false) is not { } address)
        {
            return;
        }

        byte[] addressHash = await index.ComputeAsync(tenant.TenantId, address.Email, cancellationToken).ConfigureAwait(false);
        DeliveryRecord? delivery = await db.InTransactionAsync(ct => ClaimAsync(job, address, addressHash, ct), cancellationToken).ConfigureAwait(false);
        if (delivery is null)
        {
            return;
        }

        Uri home = await site.BaseUrlAsync(cancellationToken).ConfigureAwait(false);
        Text text = await words.ForAsync(address.Locale, cancellationToken).ConfigureAwait(false);
        string token = await unsubscribe.TokenAsync(job.UserId, job.Kind, cancellationToken).ConfigureAwait(false);
        EmailMessage email = Compose(address.Email, text, job, home, token);

        DeliveryReceipt receipt;
        try
        {
            receipt = await sender.SendAsync(email, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await SetAsync(delivery.Id, DeliveryStates.Queued, null, null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (receipt.Accepted)
        {
            await SetAsync(delivery.Id, DeliveryStates.Sent, receipt.ProviderReference, null, cancellationToken).ConfigureAwait(false);
        }
        else if (receipt.ErrorCode is { } code && TryAgain.Contains(code))
        {
            await SetAsync(delivery.Id, DeliveryStates.Queued, null, null, cancellationToken).ConfigureAwait(false);
            throw new NotificationEmailUnavailableException($"The mail server can't take an email now ({code}).");
        }
        else
        {
            await SetAsync(delivery.Id, DeliveryStates.Failed, null, receipt.ErrorCode ?? "refused", cancellationToken).ConfigureAwait(false);
            LogRefused(logger, job.Kind, receipt.ErrorCode);
        }
    }

    /// <summary>
    /// The email, in <paramref name="t"/>'s language, every value encoded: the notification's
    /// title as the subject, its words, a link to it, and why it came with how to stop it.
    /// </summary>
    public static EmailMessage Compose(string to, Text t, Payload job, Uri home, string unsubscribeToken)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(home);
        NotificationWords said = NotificationText.Render(t, job.TitleKey, job.Arguments);
        string query = $"?{EmailUnsubscribe.TokenParameter}={Uri.EscapeDataString(unsubscribeToken)}";
        Uri open = new(home, (job.DeepLink ?? "").TrimStart('/'));
        Uri stopPage = new(home, EmailUnsubscribe.PagePath + query);
        Uri oneClick = new(home, EmailUnsubscribe.OneClickPath + query);
        string why = t.Format("email.notification.why", ("kind", t["app.notify_kind." + job.Kind]));
        string stop = t["email.notification.stop"];
        string button = t["email.notification.open"];

        string plain = string.Join("\n\n", said.Body, $"{button}: {open.AbsoluteUri}", why, $"{stop}: {stopPage.AbsoluteUri}");
        Locale locale = t.Locale;
        string html =
            $"""
             <div lang="{locale.Code}" dir="{locale.Direction}">
             <p>{WebUtility.HtmlEncode(said.Body)}</p>
             <p><a href="{WebUtility.HtmlEncode(open.AbsoluteUri)}">{WebUtility.HtmlEncode(button)}</a></p>
             <p>{WebUtility.HtmlEncode(why)} <a href="{WebUtility.HtmlEncode(stopPage.AbsoluteUri)}">{WebUtility.HtmlEncode(stop)}</a></p>
             </div>
             """;
        Dictionary<string, string> headers = new(StringComparer.Ordinal)
        {
            ["List-Unsubscribe"] = $"<{oneClick.AbsoluteUri}>",
            ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
        };
        return new EmailMessage(to, said.Title, html, plain, locale, Headers: headers);
    }

    /// <summary>
    /// The delivery row, marked <c>sending</c>, when this email should go now; null when it
    /// shouldn't (already sent or interrupted, switched off, suppressed, or over the day's limit),
    /// with the row saying why.
    /// </summary>
    private async Task<DeliveryRecord?> ClaimAsync(Payload job, NotificationAddress address, byte[] addressHash, CancellationToken ct)
    {
        DateTimeOffset now = clock.UtcNow;
        DeliveryRecord? delivery = await db.Deliveries.FirstOrDefaultAsync(d => d.Id == job.DeliveryId, ct).ConfigureAwait(false);
        if (delivery is { State: DeliveryStates.Sending })
        {
            delivery.State = DeliveryStates.Failed;
            delivery.FailedAt = now;
            delivery.ErrorCode = "interrupted";
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return null;
        }

        if (delivery is { State: not DeliveryStates.Queued })
        {
            return null;
        }

        bool wanted = await db.Preferences.AnyAsync(p => p.UserId == job.UserId && p.NotificationKind == job.Kind
            && p.Channel == NotificationChannels.Email && p.IsEnabled, ct).ConfigureAwait(false);
        if (!wanted)
        {
            return null;
        }

        if (delivery is null)
        {
            delivery = new DeliveryRecord
            {
                Id = job.DeliveryId,
                TenantId = tenant.TenantId.Value,
                NotificationId = job.NotificationId,
                UserId = job.UserId,
                Channel = NotificationChannels.Email,
                TemplateKey = job.TitleKey,
                Locale = address.Locale,
                AddressHash = addressHash,
                Provider = Provider,
                QueuedAt = now,
            };
            db.Deliveries.Add(delivery);
        }

        DateTimeOffset dayAgo = now.AddDays(-1);
        if (await db.Suppressions.AnyAsync(s => s.Channel == NotificationChannels.Email && s.AddressHash == addressHash, ct).ConfigureAwait(false))
        {
            delivery.State = DeliveryStates.Suppressed;
        }
        else if (await db.Deliveries.CountAsync(d => d.UserId == job.UserId && d.Channel == NotificationChannels.Email && d.QueuedAt > dayAgo
                     && (d.State == DeliveryStates.Sending || d.State == DeliveryStates.Sent || d.State == DeliveryStates.Delivered), ct).ConfigureAwait(false) >= DailyLimit)
        {
            delivery.State = DeliveryStates.Cancelled;
            delivery.ErrorCode = "daily_limit";
        }
        else
        {
            delivery.State = DeliveryStates.Sending;
            delivery.Attempts++;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return delivery.State == DeliveryStates.Sending ? delivery : null;
    }

    private Task<int> SetAsync(Guid id, string state, string? providerRef, string? errorCode, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.UtcNow;
        return db.InTransactionAsync(ct => db.Deliveries.Where(d => d.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.State, state)
            .SetProperty(d => d.ProviderRef, d => providerRef ?? d.ProviderRef)
            .SetProperty(d => d.SentAt, d => state == DeliveryStates.Sent ? now : d.SentAt)
            .SetProperty(d => d.FailedAt, d => state == DeliveryStates.Failed ? now : d.FailedAt)
            .SetProperty(d => d.ErrorCode, d => errorCode ?? d.ErrorCode), ct), cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A {Kind} email was refused by the mail server ({ErrorCode}).")]
    private static partial void LogRefused(ILogger logger, string kind, string? errorCode);
}

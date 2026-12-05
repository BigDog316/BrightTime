using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Localisation;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Notifications.Contracts;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BrightTime.Modules.Notifications.Texts;

/// <summary>
/// When a text may go (D188): between <see cref="From"/> and <see cref="Until"/> in the tenant's
/// time zone, as US rules for texting expect, and outside the person's own quiet hours.
/// </summary>
public static class TextWindow
{
    public static readonly TimeOnly From = new(8, 0);
    public static readonly TimeOnly Until = new(21, 0);

    /// <summary>The first moment from <paramref name="now"/> a text may go.</summary>
    public static DateTimeOffset NextAllowed(DateTimeOffset now, TimeZoneInfo zone, TimeOnly? quietFrom, TimeOnly? quietTo)
    {
        ArgumentNullException.ThrowIfNull(zone);
        DateTimeOffset at = now;

        // Each step moves forward to the end of a window it's in; a few settle every case.
        for (int i = 0; i < 4; i++)
        {
            DateTime local = TimeZoneInfo.ConvertTime(at, zone).DateTime;
            TimeOnly time = TimeOnly.FromDateTime(local);
            DateTime? moved = null;
            if (time < From)
            {
                moved = local.Date + From.ToTimeSpan();
            }
            else if (time >= Until)
            {
                moved = local.Date.AddDays(1) + From.ToTimeSpan();
            }
            else if (quietFrom is { } qf && quietTo is { } qt && qf != qt
                     && (qf < qt ? time >= qf && time < qt : time >= qf || time < qt))
            {
                moved = (qf < qt || time < qt ? local.Date : local.Date.AddDays(1)) + qt.ToTimeSpan();
            }

            if (moved is not { } next)
            {
                return at;
            }

            at = AtLocal(next, zone);
        }

        return at;
    }

    /// <summary>A local time as an instant; one skipped by the clocks going forward is taken an hour on.</summary>
    private static DateTimeOffset AtLocal(DateTime local, TimeZoneInfo zone)
    {
        DateTime unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, zone), TimeSpan.Zero);
    }
}

/// <summary>
/// Texts one reminder (D188), booked by <see cref="NotificationRequestedHandler"/> for when the
/// window allows. Everything is checked again when it runs: that texts are still on here, that the
/// person still wants this kind by text and may have texts, that the phone is still theirs and
/// hasn't replied STOP, and that they haven't had <see cref="TextTerms.DailyLimit"/> today.
/// </summary>
/// <remarks>
/// <para>
/// The text names no program and no one: a line saying what kind of reminder it is, a link to
/// the listing on the site, and how to stop. It's worded in the account's language.
/// </para>
/// <para>
/// Sent at most once. Its <c>notify.delivery</c> row is marked <c>sending</c> before the provider
/// is asked; a run that finds it still <c>sending</c> was interrupted mid-send and doesn't try
/// again, since the text may have gone. When the provider can't be reached the row goes back to
/// <c>queued</c> and the job is retried.
/// </para>
/// </remarks>
public sealed partial class TextReminderJob(
    NotificationsDbContext db,
    ITenantContext tenant,
    IFeatureFlags flags,
    ISmsSender sender,
    IAccountPhones phones,
    IIdentityQueries identity,
    IBlindIndexer index,
    NotificationTextFactory words,
    ISiteAddress site,
    IClock clock,
    ILogger<TextReminderJob> logger) : IJobHandler
{
    public static string JobType => "notify.send_text";

    /// <summary>Where Twilio reports what became of a text, under the tenant's own address.</summary>
    public const string StatusPath = "api/v1/webhooks/sms/twilio/status";

    /// <summary>The delivery's id, the person and what to remind them of: no number and no words (the worker reads every tenant's jobs).</summary>
    public sealed record Payload(Guid DeliveryId, Guid UserId, string Kind, string? DeepLink, Guid? NotificationId, DateTimeOffset? ExpiresAt);

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _ = context.TenantId ?? throw new InvalidOperationException("A text must belong to a tenant.");
        Payload job = context.ReadPayload<Payload>();
        if (job.ExpiresAt is { } expires && expires <= clock.UtcNow)
        {
            return;
        }

        if (!sender.IsConfigured || !await flags.IsEnabledAsync(FeatureFlagKeys.Texts, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        UserId user = new(job.UserId);
        if (!(await identity.GetCapabilitiesAsync(user, cancellationToken).ConfigureAwait(false)).CanReceiveSms
            || await phones.GetConfirmedAsync(user, cancellationToken).ConfigureAwait(false) is not { } phone)
        {
            return;
        }

        byte[] phoneHash = await index.ComputeAsync(tenant.TenantId, phone.Number, cancellationToken).ConfigureAwait(false);
        DeliveryRecord? delivery = await db.InTransactionAsync(ct => ClaimAsync(job, phone, phoneHash, ct), cancellationToken).ConfigureAwait(false);
        if (delivery is null)
        {
            return;
        }

        Uri home = await site.BaseUrlAsync(cancellationToken).ConfigureAwait(false);
        Text text = await words.ForAsync(phone.Locale, cancellationToken).ConfigureAwait(false);
        string body = text.Format("sms." + job.Kind, ("link", new Uri(home, (job.DeepLink ?? "").TrimStart('/')).AbsoluteUri));

        SmsSendResult sent;
        try
        {
            sent = await sender.SendAsync(new SmsMessage(phone.Number, body, new Uri(home, StatusPath)), cancellationToken).ConfigureAwait(false);
        }
        catch (SmsUnavailableException)
        {
            await SetAsync(delivery.Id, DeliveryStates.Queued, null, null, cancellationToken).ConfigureAwait(false);
            throw;
        }

        switch (sent.Outcome)
        {
            case SmsOutcome.Sent:
                await SetAsync(delivery.Id, DeliveryStates.Sent, sent.ProviderRef, null, cancellationToken).ConfigureAwait(false);
                break;
            case SmsOutcome.OptedOut or SmsOutcome.Invalid:
                await db.InTransactionAsync(ct => TextSuppressions.AddAsync(db, tenant.TenantId.Value, phoneHash,
                    sent.Outcome == SmsOutcome.OptedOut ? SuppressionReasons.StopReply : SuppressionReasons.Invalid, clock.UtcNow, ct), cancellationToken).ConfigureAwait(false);
                await SetAsync(delivery.Id, DeliveryStates.Suppressed, null, sent.ErrorCode, cancellationToken).ConfigureAwait(false);
                break;
            default:
                await SetAsync(delivery.Id, DeliveryStates.Failed, null, sent.ErrorCode, cancellationToken).ConfigureAwait(false);
                LogRefused(logger, job.Kind, sent.ErrorCode);
                break;
        }
    }

    /// <summary>
    /// The delivery row, marked <c>sending</c>, when this text should go now; null when it
    /// shouldn't (already sent or interrupted, switched off, stopped, or over the day's limit),
    /// with the row saying why.
    /// </summary>
    private async Task<DeliveryRecord?> ClaimAsync(Payload job, AccountPhone phone, byte[] phoneHash, CancellationToken ct)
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
            && p.Channel == NotificationChannels.Sms && p.IsEnabled, ct).ConfigureAwait(false);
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
                Channel = NotificationChannels.Sms,
                TemplateKey = "sms." + job.Kind,
                Locale = phone.Locale,
                AddressHash = phoneHash,
                Provider = sender.Provider,
                QueuedAt = now,
            };
            db.Deliveries.Add(delivery);
        }

        DateTimeOffset dayAgo = now.AddDays(-1);
        if (await db.Suppressions.AnyAsync(s => s.Channel == NotificationChannels.Sms && s.AddressHash == phoneHash, ct).ConfigureAwait(false))
        {
            delivery.State = DeliveryStates.Suppressed;
        }
        else if (await db.Deliveries.CountAsync(d => d.UserId == job.UserId && d.Channel == NotificationChannels.Sms && d.QueuedAt > dayAgo
                     && (d.State == DeliveryStates.Sending || d.State == DeliveryStates.Sent || d.State == DeliveryStates.Delivered), ct).ConfigureAwait(false) >= TextTerms.DailyLimit)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "A {Kind} text was refused by the provider ({ErrorCode}).")]
    private static partial void LogRefused(ILogger logger, string kind, string? errorCode);
}

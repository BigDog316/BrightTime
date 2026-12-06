using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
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

/// <summary>
/// When the daily notification email goes (D195): one time of day for everyone, in each tenant's
/// own zone, from <c>Notifications:DigestAt</c> (7 am unless set).
/// </summary>
public sealed record DailyEmailSchedule(TimeOnly SendAt)
{
    public const string SettingName = "Notifications:DigestAt";

    public static readonly DailyEmailSchedule Default = new(new TimeOnly(7, 0));

    /// <summary>The kinds that never wait for the day's email: a reminder is about a time, and the morning may be too late.</summary>
    public static readonly IReadOnlyList<string> ComesAtOnce = [NotificationKinds.DeadlineReminder, NotificationKinds.SessionReminder];

    /// <summary>The first send time after <paramref name="now"/>, in the zone's wall clock.</summary>
    public DateTimeOffset NextAfter(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        DateTime local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        for (DateOnly day = DateOnly.FromDateTime(local); ; day = day.AddDays(1))
        {
            DateTime at = day.ToDateTime(SendAt);
            if (zone.IsInvalidTime(at))
            {
                // The clocks went forward over it: an hour on, as the clocks moved.
                at = at.AddHours(1);
            }

            DateTimeOffset when = new(at, zone.GetUtcOffset(at));
            if (when > now)
            {
                return when;
            }
        }
    }
}

/// <summary>
/// One person's daily notification email (D195): everything that waited for it, booked by
/// <see cref="NotificationRequestedHandler"/> for the first send time after the first of them.
/// </summary>
/// <remarks>
/// <para>
/// It takes what waited until its own send time (<see cref="Payload.Cutoff"/>); anything later
/// has the next day's job. Each is checked again: still on by email, and not past its time. The
/// account is checked as for any notification email (D190, D193): allowed email, a confirmed
/// address not on the suppression list, and under the day's limit, which this email counts once
/// towards.
/// </para>
/// <para>
/// What it took is deleted once the email is sent, or once it can't be; a mail server that can't
/// take it now keeps them for the next try. The email's one-click unsubscribe, and its footer
/// link, stop every kind of notification email, since that's what the email is.
/// </para>
/// </remarks>
public sealed partial class DailyEmailJob(
    NotificationsDbContext db,
    ITenantContext tenant,
    IEmailSender sender,
    IIdentityQueries identity,
    IBlindIndexer index,
    NotificationTextFactory words,
    EmailUnsubscribe unsubscribe,
    ISiteAddress site,
    IClock clock,
    ILogger<DailyEmailJob> logger) : IJobHandler
{
    public static string JobType => "notify.send_daily_email";

    public const string TemplateKey = "email.digest";

    /// <summary>The most notifications one daily email lists; it says how many more there were.</summary>
    public const int MaxItems = 50;

    /// <summary>The delivery's id, the person, and the send time it was booked for: nothing to say (the worker reads every tenant's jobs).</summary>
    public sealed record Payload(Guid DeliveryId, Guid UserId, DateTimeOffset Cutoff);

    /// <summary>One notification in the email, in the person's words.</summary>
    public sealed record Item(string Title, string Body, string? DeepLink);

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _ = context.TenantId ?? throw new InvalidOperationException("An email must belong to a tenant.");
        Payload job = context.ReadPayload<Payload>();
        UserId user = new(job.UserId);

        YouthCapabilities can = await identity.GetCapabilitiesAsync(user, cancellationToken).ConfigureAwait(false);
        if (ChannelsHeld.For(can)?.Holds(NotificationChannels.Email) == true
            || await identity.GetNotificationAddressAsync(user, cancellationToken).ConfigureAwait(false) is not { } address)
        {
            await ForgetAsync(job, cancellationToken).ConfigureAwait(false);
            return;
        }

        byte[] addressHash = await index.ComputeAsync(tenant.TenantId, address.Email, cancellationToken).ConfigureAwait(false);
        (DeliveryRecord? delivery, List<DigestItemRecord> waiting) = await db.InTransactionAsync(ct => ClaimAsync(job, address, addressHash, ct), cancellationToken).ConfigureAwait(false);
        if (delivery is null)
        {
            await ForgetAsync(job, cancellationToken).ConfigureAwait(false);
            return;
        }

        Uri home = await site.BaseUrlAsync(cancellationToken).ConfigureAwait(false);
        Text text = await words.ForAsync(address.Locale, cancellationToken).ConfigureAwait(false);
        string token = await unsubscribe.TokenAsync(job.UserId, EmailUnsubscribe.AllKinds, cancellationToken).ConfigureAwait(false);
        List<Item> items = [.. waiting.Select(w =>
        {
            NotificationWords said = NotificationText.Render(text, w.TitleKey, Arguments(w.Arguments));
            return new Item(said.Title, said.Body, w.DeepLink);
        })];
        EmailMessage email = Compose(address.Email, text, items, home, token);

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
        else if (receipt.ErrorCode is { } code && NotificationEmailJob.IsWorthTryingAgain(code))
        {
            await SetAsync(delivery.Id, DeliveryStates.Queued, null, null, cancellationToken).ConfigureAwait(false);
            throw new NotificationEmailUnavailableException($"The mail server can't take an email now ({code}).");
        }
        else
        {
            await SetAsync(delivery.Id, DeliveryStates.Failed, null, receipt.ErrorCode ?? "refused", cancellationToken).ConfigureAwait(false);
            LogRefused(logger, receipt.ErrorCode);
        }

        await ForgetAsync(job, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The email, in <paramref name="t"/>'s language, every value encoded: each notification's
    /// title, words and link, newest first, then why it came, how to stop it, and the settings.
    /// </summary>
    public static EmailMessage Compose(string to, Text t, IReadOnlyList<Item> items, Uri home, string unsubscribeToken)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(home);
        string query = $"?{EmailUnsubscribe.TokenParameter}={Uri.EscapeDataString(unsubscribeToken)}";
        Uri stopPage = new(home, EmailUnsubscribe.PagePath + query);
        Uri oneClick = new(home, EmailUnsubscribe.OneClickPath + query);
        Uri settings = new(home, "account/notifications");
        string open = t["email.notification.open"];
        string stop = t["email.notification.stop"];
        string choose = t["email.digest.choose"];
        string why = t["email.digest.why"];
        string intro = t["email.digest.intro"];
        IReadOnlyList<Item> shown = items.Count > MaxItems ? [.. items.Take(MaxItems)] : items;
        string? more = items.Count > MaxItems ? t.Format("email.digest.more", ("count", items.Count - MaxItems)) : null;

        StringBuilder plain = new();
        plain.Append(intro);
        StringBuilder html = new();
        Locale locale = t.Locale;
        html.Append(CultureInfo.InvariantCulture, $"<div lang=\"{locale.Code}\" dir=\"{locale.Direction}\">");
        html.Append(CultureInfo.InvariantCulture, $"<p>{WebUtility.HtmlEncode(intro)}</p>");
        foreach (Item item in shown)
        {
            Uri link = new(home, (item.DeepLink ?? "").TrimStart('/'));
            plain.Append(CultureInfo.InvariantCulture, $"\n\n{item.Title}\n{item.Body}\n{open}: {link.AbsoluteUri}");
            html.Append(CultureInfo.InvariantCulture, $"<p><strong>{WebUtility.HtmlEncode(item.Title)}</strong><br>{WebUtility.HtmlEncode(item.Body)}<br>"
                + $"<a href=\"{WebUtility.HtmlEncode(link.AbsoluteUri)}\">{WebUtility.HtmlEncode(open)}</a></p>");
        }

        if (more is not null)
        {
            plain.Append(CultureInfo.InvariantCulture, $"\n\n{more}");
            html.Append(CultureInfo.InvariantCulture, $"<p>{WebUtility.HtmlEncode(more)}</p>");
        }

        plain.Append(CultureInfo.InvariantCulture, $"\n\n{why}\n{stop}: {stopPage.AbsoluteUri}\n{choose}: {settings.AbsoluteUri}");
        html.Append(CultureInfo.InvariantCulture, $"<p>{WebUtility.HtmlEncode(why)} <a href=\"{WebUtility.HtmlEncode(stopPage.AbsoluteUri)}\">{WebUtility.HtmlEncode(stop)}</a> · "
            + $"<a href=\"{WebUtility.HtmlEncode(settings.AbsoluteUri)}\">{WebUtility.HtmlEncode(choose)}</a></p></div>");

        Dictionary<string, string> headers = new(StringComparer.Ordinal)
        {
            ["List-Unsubscribe"] = $"<{oneClick.AbsoluteUri}>",
            ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
        };
        return new EmailMessage(to, t["email.digest.subject"], html.ToString(), plain.ToString(), locale, Headers: headers);
    }

    /// <summary>
    /// The delivery row, marked <c>sending</c>, and what goes in the email, when it should go now;
    /// a null delivery when it shouldn't (already sent or interrupted, nothing still wanted,
    /// suppressed, or over the day's limit), with the row saying why where there is one.
    /// </summary>
    private async Task<(DeliveryRecord?, List<DigestItemRecord>)> ClaimAsync(Payload job, NotificationAddress address, byte[] addressHash, CancellationToken ct)
    {
        DateTimeOffset now = clock.UtcNow;
        DeliveryRecord? delivery = await db.Deliveries.FirstOrDefaultAsync(d => d.Id == job.DeliveryId, ct).ConfigureAwait(false);
        if (delivery is { State: DeliveryStates.Sending })
        {
            delivery.State = DeliveryStates.Failed;
            delivery.FailedAt = now;
            delivery.ErrorCode = "interrupted";
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return (null, []);
        }

        if (delivery is { State: not DeliveryStates.Queued })
        {
            return (null, []);
        }

        // Still on by email, and not past its time: a kind switched off since, or a deadline gone, is left out.
        List<string> wanted = await db.Preferences.AsNoTracking()
            .Where(p => p.UserId == job.UserId && p.Channel == NotificationChannels.Email && p.IsEnabled)
            .Select(p => p.NotificationKind).ToListAsync(ct).ConfigureAwait(false);
        List<DigestItemRecord> waiting = await db.DigestItems.AsNoTracking()
            .Where(i => i.UserId == job.UserId && i.CreatedAt <= job.Cutoff && wanted.Contains(i.NotificationKind) && (i.ExpiresAt == null || i.ExpiresAt > now))
            .OrderByDescending(i => i.CreatedAt).ThenBy(i => i.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (waiting.Count == 0)
        {
            return (null, []);
        }

        if (delivery is null)
        {
            delivery = new DeliveryRecord
            {
                Id = job.DeliveryId,
                TenantId = tenant.TenantId.Value,
                UserId = job.UserId,
                Channel = NotificationChannels.Email,
                TemplateKey = TemplateKey,
                Locale = address.Locale,
                AddressHash = addressHash,
                Provider = NotificationEmailJob.Provider,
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
                     && (d.State == DeliveryStates.Sending || d.State == DeliveryStates.Sent || d.State == DeliveryStates.Delivered), ct).ConfigureAwait(false) >= NotificationEmailJob.DailyLimit)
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
        return delivery.State == DeliveryStates.Sending ? (delivery, waiting) : (null, []);
    }

    /// <summary>The title's arguments, as the handler stored them; none when they don't read.</summary>
    internal static IReadOnlyDictionary<string, string> Arguments(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    /// <summary>Deletes what waited for this email: sent, or never to be.</summary>
    private Task<int> ForgetAsync(Payload job, CancellationToken cancellationToken) =>
        db.InTransactionAsync(ct => db.DigestItems.Where(i => i.UserId == job.UserId && i.CreatedAt <= job.Cutoff).ExecuteDeleteAsync(ct), cancellationToken);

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "A daily notification email was refused by the mail server ({ErrorCode}).")]
    private static partial void LogRefused(ILogger logger, string? errorCode);
}

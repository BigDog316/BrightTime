using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Notifications.Contracts;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Notifications.Texts;

/// <summary>What a callback came to.</summary>
public enum TextCallbackOutcome
{
    Applied,

    /// <summary>Genuine, but about nothing kept here.</summary>
    Ignored,

    /// <summary>The signature doesn't verify, or no provider is configured.</summary>
    NotVerified,
}

/// <summary>
/// What Twilio reports (D188): what became of a text, and replies to the number. Each is believed
/// only once its signature verifies.
/// </summary>
/// <remarks>
/// <para>
/// A status is queued for the worker (<see cref="TextStatusJob"/>), as a payment provider's
/// callback is: a delivery is written only by someone signed in, or by the worker.
/// </para>
/// <para>
/// A reply of STOP (or the Messaging Service's own opt-out word, which it reports as
/// <c>OptOutType</c>) adds the number to the suppression list; START takes it off again, unless
/// it's there for another reason. Twilio's Advanced Opt-Out answers the reply itself, so nothing
/// is sent back. The number is never kept: only its keyed hash.
/// </para>
/// </remarks>
public sealed class TextWebhooks(NotificationsDbContext db, ITenantContext tenant, ISmsSender sender, IBlindIndexer index, IClock clock)
{
    /// <summary>Twilio's callbacks are small forms; anything near this is not one of them.</summary>
    public const int MaxPayloadBytes = 64 * 1024;

    private static readonly HashSet<string> StopWords = new(["STOP", "STOPALL", "UNSUBSCRIBE", "CANCEL", "END", "QUIT", "REVOKE", "OPTOUT"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> StartWords = new(["START", "UNSTOP", "YES"], StringComparer.OrdinalIgnoreCase);

    public async Task<TextCallbackOutcome> StatusAsync(Uri url, IReadOnlyList<KeyValuePair<string, string>> form, string? signature, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (!sender.IsSignedByProvider(url, form, signature))
        {
            return TextCallbackOutcome.NotVerified;
        }

        string? sid = Field(form, "MessageSid");
        string? status = Field(form, "MessageStatus");
        if (sid is not { Length: <= 64 } || status is not ("delivered" or "undelivered" or "failed"))
        {
            return TextCallbackOutcome.Ignored;
        }

        // Applied in the worker: a delivery is written only with someone signed in, or by the worker.
        string? errorCode = Field(form, "ErrorCode") is { Length: <= 20 } code ? code : null;
        return await db.InTransactionAsync(async ct =>
        {
            await db.EnqueueJobAsync(new JobRequest
            {
                JobType = TextStatusJob.JobType,
                TenantId = tenant.TenantId,
                Payload = new TextStatusJob.Payload(sender.Provider, sid, status, errorCode),
                UniqueKey = $"{TextStatusJob.JobType}:{sid}:{status}",
            }, ct).ConfigureAwait(false);
            return TextCallbackOutcome.Applied;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TextCallbackOutcome> InboundAsync(Uri url, IReadOnlyList<KeyValuePair<string, string>> form, string? signature, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (!sender.IsSignedByProvider(url, form, signature))
        {
            return TextCallbackOutcome.NotVerified;
        }

        string? optOut = Field(form, "OptOutType");
        string word = (Field(form, "Body") ?? "").Trim();
        bool stop = string.Equals(optOut, "STOP", StringComparison.OrdinalIgnoreCase) || (optOut is null && StopWords.Contains(word));
        bool start = string.Equals(optOut, "START", StringComparison.OrdinalIgnoreCase) || (optOut is null && StartWords.Contains(word));
        if ((!stop && !start) || !UsPhoneNumber.TryNormalise(Field(form, "From"), out string number))
        {
            return TextCallbackOutcome.Ignored;
        }

        byte[] phoneHash = await index.ComputeAsync(tenant.TenantId, number, cancellationToken).ConfigureAwait(false);
        return await db.InTransactionAsync(async ct =>
        {
            if (stop)
            {
                await TextSuppressions.AddAsync(db, tenant.TenantId.Value, phoneHash, SuppressionReasons.StopReply, clock.UtcNow, ct).ConfigureAwait(false);
            }
            else
            {
                await db.Suppressions.Where(s => s.Channel == NotificationChannels.Sms && s.AddressHash == phoneHash && s.Reason == SuppressionReasons.StopReply)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            return TextCallbackOutcome.Applied;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string? Field(IReadOnlyList<KeyValuePair<string, string>> form, string name) =>
        form.FirstOrDefault(f => string.Equals(f.Key, name, StringComparison.Ordinal)).Value is { Length: > 0 } value ? value : null;
}

/// <summary>
/// What Twilio reported about a text (D188), applied to its delivery: forward only, so
/// <c>delivered</c>, or <c>failed</c> for <c>undelivered</c> and <c>failed</c>, and never back from
/// <c>delivered</c>, whatever order the reports arrive in. A number that can't take texts
/// (30005, 30006) goes on the suppression list.
/// </summary>
public sealed class TextStatusJob(NotificationsDbContext db, ITenantContext tenant, IClock clock) : IJobHandler
{
    public static string JobType => "notify.text_status";

    private static readonly HashSet<string> CannotText = new(["30005", "30006"], StringComparer.Ordinal);

    /// <summary>The provider's id for the text and what it reported: nothing personal.</summary>
    public sealed record Payload(string Provider, string ProviderRef, string Status, string? ErrorCode);

    public Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _ = context.TenantId ?? throw new InvalidOperationException("A text's status must belong to a tenant.");
        Payload reported = context.ReadPayload<Payload>();
        string state = reported.Status == "delivered" ? DeliveryStates.Delivered : DeliveryStates.Failed;
        return db.InTransactionAsync(async ct =>
        {
            DeliveryRecord? delivery = await db.Deliveries.FirstOrDefaultAsync(
                d => d.Provider == reported.Provider && d.ProviderRef == reported.ProviderRef && d.Channel == NotificationChannels.Sms, ct).ConfigureAwait(false);
            if (delivery is null || delivery.State == DeliveryStates.Delivered)
            {
                return false;
            }

            DateTimeOffset now = clock.UtcNow;
            delivery.State = state;
            if (state == DeliveryStates.Delivered)
            {
                delivery.DeliveredAt = now;
            }
            else
            {
                delivery.FailedAt = now;
                delivery.ErrorCode = reported.ErrorCode ?? delivery.ErrorCode;
                if (reported.ErrorCode is { } code && CannotText.Contains(code))
                {
                    await TextSuppressions.AddAsync(db, tenant.TenantId.Value, delivery.AddressHash, SuppressionReasons.Invalid, now, ct).ConfigureAwait(false);
                }
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }
}

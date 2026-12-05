using System.Globalization;
using System.Security.Cryptography;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Localisation;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Notifications.Contracts;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Notifications.Texts;

public sealed record TextChoice(string Kind, bool Enabled);

/// <summary>
/// Where a person stands with texts: whether the county offers them, whether this account may
/// have them, the phone they go to (only its last four digits), and which reminders come by text.
/// </summary>
public sealed record TextSettings(bool Offered, TextEligibility Eligibility, string? Phone, IReadOnlyList<TextChoice> Choices);

public sealed record TextCodeSent(DateTimeOffset ExpiresAt);

/// <summary>
/// Reminders by text (D188), on the person's side: adding a phone, which a 6-digit code sent to
/// it confirms, with agreement to the text terms; choosing which reminders come by text; and
/// removing the phone.
/// </summary>
/// <remarks>
/// <para>
/// Offered only where the tenant has switched texts on (<see cref="FeatureFlagKeys.Texts"/>) and
/// a provider is configured. Who may have them is Identity's to say (<see cref="IAccountPhones"/>):
/// never a child profile or an under-13 account.
/// </para>
/// <para>
/// The code is kept only as a keyed hash bound to its row, lives
/// <see cref="CodeLifetimeMinutes"/> minutes, and takes <see cref="MaxAttempts"/> tries. Codes
/// are limited per account and per number, so the page can't be used to text a stranger's
/// phone over and over. A number that replied STOP isn't sent a code: it has to reply START first.
/// </para>
/// </remarks>
public sealed class TextMessages(
    NotificationsDbContext db,
    ITenantContext tenant,
    IAccountPhones phones,
    IFeatureFlags flags,
    ISmsSender sender,
    IBlindIndexer index,
    HmacTokenHasher hasher,
    IClock clock)
{
    public const string CodePurpose = "sms-code";
    public const int CodeLifetimeMinutes = 10;
    public const int MaxAttempts = 5;
    public const int CodesPerHour = 3;
    public const int CodesPerDay = 6;

    /// <summary>Whether the county offers texts here: switched on, and a provider configured.</summary>
    public async Task<bool> IsOfferedAsync(CancellationToken cancellationToken = default) =>
        sender.IsConfigured && await flags.IsEnabledAsync(FeatureFlagKeys.Texts, cancellationToken).ConfigureAwait(false);

    public async Task<TextSettings> GetAsync(UserId user, CancellationToken cancellationToken = default)
    {
        bool offered = await IsOfferedAsync(cancellationToken).ConfigureAwait(false);
        TextEligibility eligible = await phones.GetTextEligibilityAsync(user, cancellationToken).ConfigureAwait(false);
        AccountPhone? phone = await phones.GetConfirmedAsync(user, cancellationToken).ConfigureAwait(false);
        List<PreferenceRecord> mine = await db.InTransactionAsync(ct => db.Preferences.AsNoTracking()
            .Where(p => p.UserId == user.Value && p.Channel == NotificationChannels.Sms)
            .ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        return new TextSettings(offered, eligible, phone is null ? null : UsPhoneNumber.Masked(phone.Number),
            [.. NotificationKinds.Textable.Select(k => new TextChoice(k, phone is not null && (mine.FirstOrDefault(p => p.NotificationKind == k)?.IsEnabled ?? false)))]);
    }

    /// <summary>
    /// Texts a code to <paramref name="typedPhone"/>, once the person has agreed to the text terms
    /// they were shown (<paramref name="termsHash"/>). The code's words are in <paramref name="words"/>' language.
    /// </summary>
    public async Task<Result<TextCodeSent>> StartAsync(UserId user, string? typedPhone, string? termsHash, Text words, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(words);
        if (!await IsOfferedAsync(cancellationToken).ConfigureAwait(false))
        {
            return Result<TextCodeSent>.Failure(NotOffered());
        }

        if (!string.Equals(termsHash, TextTerms.HashHex, StringComparison.OrdinalIgnoreCase))
        {
            return Result<TextCodeSent>.Failure(Error.Conflict("texts.terms_stale", "Agree to the current text terms.",
                new Dictionary<string, object> { ["current"] = TextTerms.HashHex }));
        }

        if (!UsPhoneNumber.TryNormalise(typedPhone, out string number))
        {
            return Result<TextCodeSent>.Failure(BadPhone());
        }

        TextEligibility eligible = await phones.GetTextEligibilityAsync(user, cancellationToken).ConfigureAwait(false);
        if (eligible != TextEligibility.Allowed)
        {
            return Result<TextCodeSent>.Failure(Refusal(eligible));
        }

        byte[] phoneHash = await index.ComputeAsync(tenant.TenantId, number, cancellationToken).ConfigureAwait(false);
        string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        Result<PhoneVerificationRecord> made = await db.InTransactionAsync(async ct =>
        {
            if (await IsStoppedAsync(phoneHash, ct).ConfigureAwait(false))
            {
                return Result<PhoneVerificationRecord>.Failure(Stopped());
            }

            DateTimeOffset now = clock.UtcNow;
            DateTimeOffset dayAgo = now.AddDays(-1);
            var recent = await db.PhoneVerifications.AsNoTracking()
                .Where(v => v.SentAt > dayAgo && (v.UserId == user.Value || v.PhoneBlindIndex == phoneHash))
                .Select(v => new { v.UserId, v.SentAt })
                .ToListAsync(ct).ConfigureAwait(false);
            if (recent.Count(v => v.UserId == user.Value && v.SentAt > now.AddHours(-1)) >= CodesPerHour
                || recent.Count(v => v.UserId == user.Value) >= CodesPerDay
                || recent.Count >= CodesPerDay)
            {
                return Result<PhoneVerificationRecord>.Failure(new Error(ErrorKind.RateLimited, "texts.too_many_codes",
                    "Too many codes have been sent. Try again later."));
            }

            Guid id = UuidV7.NewId();
            PhoneVerificationRecord row = new()
            {
                Id = id,
                TenantId = tenant.TenantId.Value,
                UserId = user.Value,
                PhoneBlindIndex = phoneHash,
                CodeHash = await CodeHashAsync(id, code, ct).ConfigureAwait(false),
                SentAt = now,
                ExpiresAt = now.AddMinutes(CodeLifetimeMinutes),
            };
            db.PhoneVerifications.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Result<PhoneVerificationRecord>.Success(row);
        }, cancellationToken).ConfigureAwait(false);
        if (!made.IsSuccess)
        {
            return Result<TextCodeSent>.Failure(made.Error);
        }

        SmsSendResult sent;
        try
        {
            sent = await sender.SendAsync(new SmsMessage(number,
                words.Format("sms.code", ("code", code), ("minutes", CodeLifetimeMinutes)), StatusCallback: null), cancellationToken).ConfigureAwait(false);
        }
        catch (SmsUnavailableException)
        {
            return Result<TextCodeSent>.Failure(new Error(ErrorKind.Unavailable, "texts.unavailable_now", "Texts can't be sent just now. Try again in a few minutes."));
        }

        switch (sent.Outcome)
        {
            case SmsOutcome.Sent:
                return Result<TextCodeSent>.Success(new TextCodeSent(made.Value.ExpiresAt));
            case SmsOutcome.OptedOut:
                await SuppressAsync(phoneHash, SuppressionReasons.StopReply, cancellationToken).ConfigureAwait(false);
                return Result<TextCodeSent>.Failure(Stopped());
            case SmsOutcome.Invalid:
                return Result<TextCodeSent>.Failure(Error.Validation("texts.phone_cannot_text", "That number can't get texts. Give a mobile number."));
            default:
                return Result<TextCodeSent>.Failure(new Error(ErrorKind.Unavailable, "texts.unavailable_now", "Texts can't be sent just now. Try again in a few minutes."));
        }
    }

    /// <summary>
    /// Checks the code sent to <paramref name="typedPhone"/>; when it's right, keeps the phone,
    /// records agreement to the text terms, and switches the reminders on by text.
    /// </summary>
    public async Task<Result<TextSettings>> ConfirmAsync(UserId user, string? typedPhone, string? code, CancellationToken cancellationToken = default)
    {
        if (!await IsOfferedAsync(cancellationToken).ConfigureAwait(false))
        {
            return Result<TextSettings>.Failure(NotOffered());
        }

        if (!UsPhoneNumber.TryNormalise(typedPhone, out string number))
        {
            return Result<TextSettings>.Failure(BadPhone());
        }

        string typed = string.Concat((code ?? "").Where(c => !char.IsWhiteSpace(c)));
        if (typed.Length != 6 || !typed.All(char.IsAsciiDigit))
        {
            return Result<TextSettings>.Failure(Error.Validation("texts.code", "The 6-digit code from the text."));
        }

        byte[] phoneHash = await index.ComputeAsync(tenant.TenantId, number, cancellationToken).ConfigureAwait(false);
        Result<Guid> checkedCode = await db.InTransactionAsync(async ct =>
        {
            DateTimeOffset now = clock.UtcNow;
            PhoneVerificationRecord? row = await db.PhoneVerifications
                .Where(v => v.UserId == user.Value && v.PhoneBlindIndex == phoneHash && v.VerifiedAt == null && v.ExpiresAt > now)
                .OrderByDescending(v => v.SentAt)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (row is null)
            {
                return Result<Guid>.Failure(Error.Conflict("texts.code_expired", "That code has run out. Ask for a new one."));
            }

            if (row.Attempts >= MaxAttempts)
            {
                return Result<Guid>.Failure(new Error(ErrorKind.RateLimited, "texts.code_attempts", "Too many wrong tries. Ask for a new code."));
            }

            byte[] given = await CodeHashAsync(row.Id, typed, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(row.CodeHash, given))
            {
                row.Attempts++;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return Result<Guid>.Failure(Error.Validation("texts.code_wrong", "That code isn't right. Check the text and try again."));
            }

            return Result<Guid>.Success(row.Id);
        }, cancellationToken).ConfigureAwait(false);
        if (!checkedCode.IsSuccess)
        {
            return Result<TextSettings>.Failure(checkedCode.Error);
        }

        Result<bool> kept = await phones.SetConfirmedAsync(user, number, cancellationToken).ConfigureAwait(false);
        if (!kept.IsSuccess)
        {
            return Result<TextSettings>.Failure(kept.Error);
        }

        await db.InTransactionAsync(async ct =>
        {
            DateTimeOffset now = clock.UtcNow;
            await db.PhoneVerifications.Where(v => v.Id == checkedCode.Value)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.VerifiedAt, now), ct).ConfigureAwait(false);
            await ChooseAsync(user, NotificationKinds.Textable.Select(k => new TextChoice(k, true)), ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return Result<TextSettings>.Success(await GetAsync(user, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Which reminders come by text. Needs a confirmed phone.</summary>
    public async Task<Result<TextSettings>> SetChoicesAsync(UserId user, IReadOnlyList<TextChoice> choices, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(choices);
        if (choices.FirstOrDefault(c => !NotificationKinds.Textable.Contains(c.Kind)) is not null)
        {
            return Result<TextSettings>.Failure(Error.Validation("texts.unknown_kind", $"Kinds: {string.Join(", ", NotificationKinds.Textable)}."));
        }

        if (await phones.GetConfirmedAsync(user, cancellationToken).ConfigureAwait(false) is null)
        {
            return Result<TextSettings>.Failure(Error.Conflict("texts.no_phone", "Add a phone first."));
        }

        await db.InTransactionAsync(async ct =>
        {
            await ChooseAsync(user, choices, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return Result<TextSettings>.Success(await GetAsync(user, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Forgets the phone, switches every reminder off by text, and cancels any not yet sent. True when there was one.</summary>
    public async Task<bool> RemoveAsync(UserId user, CancellationToken cancellationToken = default)
    {
        bool had = await phones.RemoveAsync(user, cancellationToken).ConfigureAwait(false);
        await db.InTransactionAsync(async ct =>
        {
            await db.Preferences.Where(p => p.UserId == user.Value && p.Channel == NotificationChannels.Sms)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.Deliveries.Where(d => d.UserId == user.Value && d.Channel == NotificationChannels.Sms && d.State == DeliveryStates.Queued)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, DeliveryStates.Cancelled), ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return had;
    }

    internal static Error Refusal(TextEligibility eligible) => eligible == TextEligibility.NeedsGuardian
        ? Error.Forbidden("texts.needs_guardian", "A parent or guardian manages this account's consents, and hasn't agreed to messages.")
        : Error.Forbidden("texts.not_for_this_account", "This account can't have texts.");

    private static Error NotOffered() => new(ErrorKind.Unavailable, "texts.not_offered", "Texts aren't offered here.");

    private static Error BadPhone() => Error.Validation("texts.phone", "A US mobile number, such as (518) 555-0142.");

    private static Error Stopped() => Error.Conflict("texts.stopped",
        "This number replied STOP to our texts. Reply START to one of them, then try again.");

    private ValueTask<byte[]> CodeHashAsync(Guid id, string code, CancellationToken ct) =>
        hasher.HashAsync(tenant.TenantId, CodePurpose, id.ToString("N") + ":" + code, ct);

    private Task<bool> IsStoppedAsync(byte[] phoneHash, CancellationToken ct) =>
        db.Suppressions.AnyAsync(s => s.Channel == NotificationChannels.Sms && s.AddressHash == phoneHash, ct);

    private Task<int> SuppressAsync(byte[] phoneHash, string reason, CancellationToken cancellationToken) =>
        db.InTransactionAsync(ct => TextSuppressions.AddAsync(db, tenant.TenantId.Value, phoneHash, reason, clock.UtcNow, ct), cancellationToken);

    private async Task ChooseAsync(UserId user, IEnumerable<TextChoice> choices, CancellationToken ct)
    {
        List<PreferenceRecord> mine = await db.Preferences
            .Where(p => p.UserId == user.Value && p.Channel == NotificationChannels.Sms)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (TextChoice choice in choices)
        {
            PreferenceRecord? row = mine.FirstOrDefault(p => p.NotificationKind == choice.Kind);
            if (row is null)
            {
                row = new PreferenceRecord { UserId = user.Value, TenantId = tenant.TenantId.Value, NotificationKind = choice.Kind, Channel = NotificationChannels.Sms };
                db.Preferences.Add(row);
                mine.Add(row);
            }

            row.IsEnabled = choice.Enabled;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>The numbers nothing more is texted to (<c>notify.suppression_list</c>), by keyed hash.</summary>
internal static class TextSuppressions
{
    /// <summary>Adds the number, or gives an entry already there this reason; in the caller's transaction.</summary>
    public static Task<int> AddAsync(NotificationsDbContext db, Guid tenantId, byte[] phoneHash, string reason, DateTimeOffset now, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync(
            $"""
             insert into notify.suppression_list (tenant_id, channel, address_hash, reason, added_at)
             values ({tenantId}, 'sms', {phoneHash}, {reason}, {now})
             on conflict (tenant_id, channel, address_hash) do update set reason = excluded.reason, added_at = excluded.added_at
             """, ct);
}

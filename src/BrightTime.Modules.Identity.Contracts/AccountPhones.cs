using System.Security.Cryptography;
using System.Text;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Modules.Identity.Contracts;

/// <summary>Whether an account may have texts sent to a phone (D188).</summary>
public enum TextEligibility
{
    Allowed,

    /// <summary>A child profile, an under-13 account, or an account that isn't active: never.</summary>
    NotForThisAccount,

    /// <summary>A young person whose guardian manages their consents and hasn't agreed to messages for them.</summary>
    NeedsGuardian,
}

/// <summary>A confirmed phone, in E.164, and the account's language for what is sent to it.</summary>
public sealed record AccountPhone(string Number, string? Locale)
{
    /// <summary>Never the number: a logged phone must not carry it.</summary>
    public override string ToString() => $"AccountPhone {{ Locale = {Locale} }}";
}

/// <summary>
/// The phone on an account (D188): set only once the person has shown it's theirs with a code
/// sent to it, and agreed to the text terms; encrypted, and found by a keyed hash.
/// </summary>
public interface IAccountPhones
{
    Task<TextEligibility> GetTextEligibilityAsync(UserId user, CancellationToken cancellationToken = default);

    /// <summary>The account's confirmed phone, or null.</summary>
    Task<AccountPhone?> GetConfirmedAsync(UserId user, CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps <paramref name="number"/> (E.164) as the account's confirmed phone and records its
    /// agreement to <see cref="TextTerms"/>. The caller has checked the code; this checks the account.
    /// </summary>
    Task<Result<bool>> SetConfirmedAsync(UserId user, string number, CancellationToken cancellationToken = default);

    /// <summary>Forgets the account's phone. True when it had one.</summary>
    Task<bool> RemoveAsync(UserId user, CancellationToken cancellationToken = default);
}

/// <summary>
/// What a person agrees to when they add a phone for texts (D188): the disclosures US carriers
/// want before a program's first text. A <c>consent_record</c> of kind <c>sms_terms</c> names the
/// version and the hash of these words.
/// </summary>
/// <remarks><b>A draft</b> for counsel, English only until reviewed and translated (Q13), as the terms of use are.</remarks>
public static class TextTerms
{
    public const string Kind = "sms_terms";

    public const string Version = "2026-12-05.draft";

    /// <summary>The most texts one person is sent in a day; the terms say so.</summary>
    public const int DailyLimit = 5;

    public static string Text { get; } =
        $"""
        BrightTime text reminders. If you add your phone, we'll text you the reminders you choose: when sign-up for a program closes, or before a session you asked to be reminded of. How many you get depends on the reminders you set, and never more than {DailyLimit} a day.

        Message and data rates may apply. Reply STOP to stop all texts, or HELP for help. You can also remove your phone from your account at any time.

        We use your number only for these texts and to check that it's yours. We don't sell it or share it for marketing. Carriers aren't liable for texts that are late or don't arrive.
        """;

    public static byte[] Hash { get; } = SHA256.HashData(Encoding.UTF8.GetBytes(Text));

    public static string HashHex { get; } = Convert.ToHexStringLower(Hash);
}

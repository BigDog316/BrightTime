namespace BrightTime.Modules.Platform.Contracts;

/// <summary>
/// A job (D206): email a partner's key's contact that the key's last day is coming, or has passed.
/// Booked by the night's key sweep; sent by the host, which has the mail server and the county's
/// wording. Booked again each night it's due: the key's row says whether the contact was told.
/// </summary>
public sealed record ApiKeyExpiryMail(Guid ClientId, DateOnly LastDay, string Notice)
{
    public const string JobType = "platform.api_key_expiry_mail";

    /// <summary>The last day is coming.</summary>
    public const string Expiring = "expiring";

    /// <summary>The last day has passed.</summary>
    public const string Lapsed = "lapsed";

    /// <summary>One waiting per key, last day and notice.</summary>
    public string Key => $"{JobType}:{ClientId:N}:{LastDay:yyyyMMdd}:{Notice}";
}

/// <summary>
/// What a key's contact is sent (D206): where to, the key's name and public id (never its
/// secret), its last day, and the county's region, for the words.
/// </summary>
public sealed record ApiKeyLetter(string To, string Name, string ClientId, DateOnly LastDay, string Region);

/// <summary>The partners' keys' letters, as the host's mail job reads them (D206).</summary>
public interface IApiKeyLetters
{
    /// <summary>
    /// The letter, or null when there's nothing to send: the key is off, revoked or has no
    /// contact; its last day is no longer <paramref name="lastDay"/>; the notice no longer fits
    /// the day (a warning after it, or a lapse before); or the contact was told already.
    /// </summary>
    Task<ApiKeyLetter?> LetterAsync(Guid clientId, DateOnly lastDay, string notice, CancellationToken cancellationToken = default);

    /// <summary>Records that the contact was told of <paramref name="lastDay"/>.</summary>
    Task MarkToldAsync(Guid clientId, DateOnly lastDay, string notice, CancellationToken cancellationToken = default);
}

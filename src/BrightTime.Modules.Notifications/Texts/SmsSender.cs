using System.Globalization;
using System.Text;

namespace BrightTime.Modules.Notifications.Texts;

/// <summary>One text to one phone, already in its words. <paramref name="StatusCallback"/> is where the provider reports what became of it.</summary>
public sealed record SmsMessage(string To, string Body, Uri? StatusCallback)
{
    /// <summary>Never the number or the words: a logged message must not carry either.</summary>
    public override string ToString() => $"SmsMessage {{ Length = {Body.Length} }}";
}

/// <summary>What became of one text, as the provider answered.</summary>
public enum SmsOutcome
{
    /// <summary>Taken by the provider, under <see cref="SmsSendResult.ProviderRef"/>.</summary>
    Sent,

    /// <summary>The phone replied STOP: nothing more goes to it until it replies START.</summary>
    OptedOut,

    /// <summary>Not a phone that can be texted.</summary>
    Invalid,

    /// <summary>Refused for another reason that trying again won't change.</summary>
    Refused,
}

public sealed record SmsSendResult(SmsOutcome Outcome, string? ProviderRef = null, string? ErrorCode = null);

/// <summary>The provider couldn't be reached, or asked us to slow down: worth trying again later.</summary>
public sealed class SmsUnavailableException : Exception
{
    public SmsUnavailableException()
    {
    }

    public SmsUnavailableException(string message)
        : base(message)
    {
    }

    public SmsUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Sends texts (D188): through Twilio once <c>Sms:Twilio</c> is configured, else not at all.</summary>
public interface ISmsSender
{
    /// <summary>The provider's name, as <c>notify.delivery.provider</c> keeps it.</summary>
    string Provider { get; }

    bool IsConfigured { get; }

    /// <summary>Sends one text. Throws <see cref="SmsUnavailableException"/> when trying again later might work.</summary>
    Task<SmsSendResult> SendAsync(SmsMessage message, CancellationToken cancellationToken);

    /// <summary>Whether a callback to <paramref name="url"/> with these form fields carries the provider's signature.</summary>
    bool IsSignedByProvider(Uri url, IReadOnlyList<KeyValuePair<string, string>> form, string? signature);
}

/// <summary>No provider is configured: texts are neither offered nor sent.</summary>
public sealed class NoSmsSender : ISmsSender
{
    public string Provider => "none";

    public bool IsConfigured => false;

    public Task<SmsSendResult> SendAsync(SmsMessage message, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No text provider is configured (Sms:Twilio).");

    public bool IsSignedByProvider(Uri url, IReadOnlyList<KeyValuePair<string, string>> form, string? signature) => false;
}

/// <summary>A US phone number as people type it, and as E.164 (D188): texts go only to US numbers.</summary>
public static class UsPhoneNumber
{
    /// <summary>The most characters a typed number may have, spaces and punctuation included.</summary>
    public const int MaxLength = 30;

    /// <summary>
    /// <c>+1</c> and ten digits, when <paramref name="typed"/> is a North American number: an area
    /// code and an exchange that don't start with 0 or 1, with an optional leading 1 or +1, and
    /// any spaces, dots, dashes or brackets between.
    /// </summary>
    public static bool TryNormalise(string? typed, out string e164)
    {
        e164 = "";
        if (string.IsNullOrWhiteSpace(typed) || typed.Length > MaxLength)
        {
            return false;
        }

        StringBuilder digits = new(11);
        string text = typed.Trim();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsAsciiDigit(c))
            {
                digits.Append(c);
            }
            else if (c == '+' && i == 0)
            {
                continue;
            }
            else if (c is not (' ' or '-' or '.' or '(' or ')'))
            {
                return false;
            }
        }

        string number = digits.ToString();
        if (number.Length == 11 && number[0] == '1')
        {
            number = number[1..];
        }

        if (number.Length != 10 || number[0] is '0' or '1' || number[3] is '0' or '1')
        {
            return false;
        }

        e164 = "+1" + number;
        return true;
    }

    /// <summary>The last four digits, as a page shows the number: "••• ••• 0142".</summary>
    public static string Masked(string e164)
    {
        ArgumentNullException.ThrowIfNull(e164);
        return string.Create(CultureInfo.InvariantCulture, $"••• ••• {e164[^4..]}");
    }
}

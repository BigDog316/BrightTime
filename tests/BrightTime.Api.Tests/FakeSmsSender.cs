using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using BrightTime.Modules.Notifications.Texts;

namespace BrightTime.TestDoubles;

/// <summary>
/// Texts that go nowhere (D188): each is kept to be read back, a number told to have replied STOP
/// is refused as Twilio refuses it, and callbacks are signed with <see cref="AuthToken"/>.
/// </summary>
public sealed partial class FakeSmsSender : ISmsSender
{
    public const string AuthToken = "test-twilio-auth-token";

    public ConcurrentQueue<SmsMessage> Sent { get; } = new();

    /// <summary>Numbers Twilio would refuse as having replied STOP.</summary>
    public ConcurrentDictionary<string, bool> OptedOut { get; } = new(StringComparer.Ordinal);

    public string Provider => TwilioSmsSender.ProviderName;

    public bool IsConfigured => true;

    public Task<SmsSendResult> SendAsync(SmsMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (OptedOut.ContainsKey(message.To))
        {
            return Task.FromResult(new SmsSendResult(SmsOutcome.OptedOut, ErrorCode: "21610"));
        }

        Sent.Enqueue(message);
        return Task.FromResult(new SmsSendResult(SmsOutcome.Sent, "SM" + Guid.NewGuid().ToString("N")));
    }

    public bool IsSignedByProvider(Uri url, IReadOnlyList<KeyValuePair<string, string>> form, string? signature) =>
        TwilioSmsSender.IsSigned(AuthToken, url, form, signature);

    /// <summary>The code in the last text to <paramref name="number"/>.</summary>
    public string LastCodeTo(string number) =>
        Code().Match(Sent.Last(m => m.To == number).Body).Value;

    /// <summary>A callback's signature, as Twilio would make it.</summary>
    public static string Sign(Uri url, IReadOnlyList<KeyValuePair<string, string>> form) =>
        Convert.ToBase64String(TwilioSmsSender.Sign(AuthToken, url, form));

    [GeneratedRegex(@"\b\d{6}\b")]
    private static partial Regex Code();
}

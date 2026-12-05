using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BrightTime.Modules.Notifications.Texts;

/// <summary>Where Twilio is (<c>Sms:Twilio:*</c>). Unset, no texts are offered or sent.</summary>
public sealed class TwilioOptions
{
    public const string SectionName = "Sms:Twilio";

    /// <summary>The account's SID (<c>AC…</c>).</summary>
    public string? AccountSid { get; set; }

    /// <summary>The account's auth token. A secret: from the deployment's secret store, never from a committed file.</summary>
    public string? AuthToken { get; set; }

    /// <summary>
    /// The Messaging Service (<c>MG…</c>) the texts go from: it holds the registered number and
    /// the A2P 10DLC campaign, and its Advanced Opt-Out answers STOP and HELP.
    /// </summary>
    public string? MessagingServiceSid { get; set; }

    /// <summary>Twilio's API, for a test to point elsewhere.</summary>
    public Uri BaseUrl { get; set; } = new("https://api.twilio.com/");

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(AccountSid) && !string.IsNullOrWhiteSpace(AuthToken) && !string.IsNullOrWhiteSpace(MessagingServiceSid);
}

/// <summary>
/// Texts through Twilio's Messages API (D188), from the configured Messaging Service. Twilio's
/// signature on its callbacks is checked here too, since it's keyed by the same auth token.
/// </summary>
/// <remarks>
/// A number that replied STOP comes back as error 21610 and is <see cref="SmsOutcome.OptedOut"/>;
/// a number that can't take texts (21211, 21614) is <see cref="SmsOutcome.Invalid"/>. A refusal
/// for being too fast (429), or Twilio failing (5xx) or out of reach, is
/// <see cref="SmsUnavailableException"/>, so the job tries again later.
/// </remarks>
public sealed class TwilioSmsSender(HttpClient http, TwilioOptions options) : ISmsSender
{
    public const string ProviderName = "twilio";

    /// <summary>The header Twilio signs its callbacks in.</summary>
    public const string SignatureHeader = "X-Twilio-Signature";

    public string Provider => ProviderName;

    public bool IsConfigured => options.IsConfigured;

    public async Task<SmsSendResult> SendAsync(SmsMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        List<KeyValuePair<string, string>> form =
        [
            new("To", message.To),
            new("MessagingServiceSid", options.MessagingServiceSid!),
            new("Body", message.Body),
        ];
        if (message.StatusCallback is { } callback)
        {
            form.Add(new("StatusCallback", callback.AbsoluteUri));
        }

        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(options.BaseUrl, $"2010-04-01/Accounts/{Uri.EscapeDataString(options.AccountSid!)}/Messages.json"))
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(options.AccountSid + ":" + options.AuthToken)));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new SmsUnavailableException("Twilio couldn't be reached.", e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SmsUnavailableException("Twilio didn't answer in time.", e);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return new SmsSendResult(SmsOutcome.Sent, ProviderRef: Read(body, "sid"));
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            {
                throw new SmsUnavailableException($"Twilio answered {(int)response.StatusCode}.");
            }

            string code = Read(body, "code") ?? ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return code switch
            {
                "21610" => new SmsSendResult(SmsOutcome.OptedOut, ErrorCode: code),
                "21211" or "21614" => new SmsSendResult(SmsOutcome.Invalid, ErrorCode: code),
                _ => new SmsSendResult(SmsOutcome.Refused, ErrorCode: code),
            };
        }
    }

    public bool IsSignedByProvider(Uri url, IReadOnlyList<KeyValuePair<string, string>> form, string? signature) =>
        options.IsConfigured && IsSigned(options.AuthToken!, url, form, signature);

    /// <summary>
    /// Twilio's request signature: HMAC-SHA1, keyed by the auth token, of the full URL it called
    /// followed by each form field's name and value, by name in ordinal order; then base64.
    /// </summary>
    public static bool IsSigned(string authToken, Uri url, IReadOnlyList<KeyValuePair<string, string>> form, string? signature)
    {
        ArgumentNullException.ThrowIfNull(authToken);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(form);
        if (string.IsNullOrEmpty(signature))
        {
            return false;
        }

        byte[] expected = Sign(authToken, url, form);
        byte[] given;
        try
        {
            given = Convert.FromBase64String(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    /// <summary>The signature itself, for a test to sign a callback as Twilio would.</summary>
    public static byte[] Sign(string authToken, Uri url, IReadOnlyList<KeyValuePair<string, string>> form)
    {
        ArgumentNullException.ThrowIfNull(authToken);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(form);
        StringBuilder signed = new(url.OriginalString);
        foreach (KeyValuePair<string, string> field in form.OrderBy(f => f.Key, StringComparer.Ordinal).ThenBy(f => f.Value, StringComparer.Ordinal))
        {
            signed.Append(field.Key).Append(field.Value);
        }

        // Twilio's scheme, not a choice: the signature it sends is HMAC-SHA1. Only compared, never relied on to keep a secret.
#pragma warning disable CA5350
        return HMACSHA1.HashData(Encoding.UTF8.GetBytes(authToken), Encoding.UTF8.GetBytes(signed.ToString()));
#pragma warning restore CA5350
    }

    private static string? Read(string body, string property)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(property, out JsonElement value)
                ? value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace BrightTime.Modules.Integrations.OneRoster;

/// <summary>
/// How a connection signs in to a district's OneRoster service (D160): OAuth 2 client credentials,
/// held in the vault under the connection's <c>credential_ref</c> as
/// <c>{"client_id": "…", "client_secret": "…", "token_url": "https://…"}</c>.
/// </summary>
public sealed record OneRosterCredentials(string ClientId, string ClientSecret, Uri TokenUrl)
{
    /// <summary>Reads the vault's text; anything missing or not https is refused.</summary>
    public static OneRosterCredentials Parse(string secret) =>
        TryParse(secret) ?? throw new OneRosterException(OneRosterErrors.Credentials);

    /// <summary>
    /// Reads the vault's text, or null when anything is missing or not https. An Ed-Fi connection's
    /// credentials are kept the same way (D166).
    /// </summary>
    public static OneRosterCredentials? TryParse(string secret)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(secret);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? id = root.TryGetProperty("client_id", out JsonElement i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            string? key = root.TryGetProperty("client_secret", out JsonElement s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            string? url = root.TryGetProperty("token_url", out JsonElement u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            return string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key)
                   || !Uri.TryCreate(url, UriKind.Absolute, out Uri? token) || token.Scheme != Uri.UriSchemeHttps
                ? null
                : new OneRosterCredentials(id, key, token);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Why a sync stopped, as the codes <c>roster_sync_run.error</c> keeps: never the district's own words.</summary>
public static class OneRosterErrors
{
    public const string Credentials = "oneroster.credentials";
    public const string Token = "oneroster.token";
    public const string Response = "oneroster.response";
    public const string TooMany = "oneroster.too_many";
    public const string Unreachable = "oneroster.unreachable";

    /// <summary><c>oneroster.http_401</c> and so on.</summary>
    public static string Http(int status) => "oneroster.http_" + status.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A sync that couldn't go on; <see cref="Exception.Message"/> is one of <see cref="OneRosterErrors"/>.</summary>
public sealed class OneRosterException : Exception
{
    public OneRosterException()
    {
    }

    public OneRosterException(string code)
        : base(code)
    {
    }

    public OneRosterException(string code, Exception inner)
        : base(code, inner)
    {
    }
}

/// <summary>
/// Reads a district's OneRoster 1.2 rostering service (D160). Asks only for the fields it's given
/// (<c>fields=</c>), a page at a time (<c>limit</c>, <c>offset</c>), and hands back each record as it
/// arrived; deciding what to keep is the sync's. The base address is the service root, up to and
/// including <c>/ims/oneroster/rostering/v1p2</c>.
/// </summary>
public sealed class OneRosterClient(HttpClient http)
{
    /// <summary>Read-only rostering, plus demographics for a day of birth.</summary>
    public const string CoreScope = "https://purl.imsglobal.org/spec/or/v1p2/scope/roster-core.readonly";
    public const string DemographicsScope = "https://purl.imsglobal.org/spec/or/v1p2/scope/roster-demographics.readonly";

    public const int PageSize = 500;

    /// <summary>More than this many records in one collection is refused, not read: a county's district is far smaller.</summary>
    public const int MaxRecords = 200_000;

    /// <summary>Exchanges the client credentials for an access token.</summary>
    public async Task<string> TokenAsync(OneRosterCredentials credentials, bool demographics, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        using HttpRequestMessage request = new(HttpMethod.Post, credentials.TokenUrl)
        {
            Content = new FormUrlEncodedContent(
            [
                new("grant_type", "client_credentials"),
                new("scope", demographics ? CoreScope + " " + DemographicsScope : CoreScope),
            ]),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(credentials.ClientId) + ":" + Uri.EscapeDataString(credentials.ClientSecret))));
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new OneRosterException(OneRosterErrors.Token);
        }

        try
        {
            using JsonDocument doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return doc.RootElement.TryGetProperty("access_token", out JsonElement token) && token.GetString() is { Length: > 0 } value
                ? value
                : throw new OneRosterException(OneRosterErrors.Token);
        }
        catch (JsonException ex)
        {
            throw new OneRosterException(OneRosterErrors.Token, ex);
        }
    }

    /// <summary>
    /// Every record of <paramref name="collection"/> (<c>students</c>, <c>users</c>, <c>schools</c>,
    /// <c>demographics</c>), each one cloned from its page, with only <paramref name="fields"/> asked for.
    /// </summary>
    public async IAsyncEnumerable<JsonElement> ReadAsync(
        Uri serviceRoot, string token, string collection, IReadOnlyCollection<string> fields,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(serviceRoot);
        ArgumentNullException.ThrowIfNull(fields);
        string root = serviceRoot.AbsoluteUri.TrimEnd('/');
        string select = Uri.EscapeDataString(string.Join(',', fields));
        for (int offset = 0; ; offset += PageSize)
        {
            if (offset >= MaxRecords)
            {
                throw new OneRosterException(OneRosterErrors.TooMany);
            }

            Uri page = new($"{root}/{collection}?limit={PageSize}&offset={offset.ToString(CultureInfo.InvariantCulture)}&fields={select}");
            using HttpRequestMessage request = new(HttpMethod.Get, page);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new OneRosterException(OneRosterErrors.Http((int)response.StatusCode));
            }

            List<JsonElement> records = [];
            try
            {
                using JsonDocument doc = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!doc.RootElement.TryGetProperty(collection, out JsonElement list) || list.ValueKind != JsonValueKind.Array)
                {
                    throw new OneRosterException(OneRosterErrors.Response);
                }

                foreach (JsonElement record in list.EnumerateArray())
                {
                    records.Add(record.Clone());
                }
            }
            catch (JsonException ex)
            {
                throw new OneRosterException(OneRosterErrors.Response, ex);
            }

            foreach (JsonElement record in records)
            {
                yield return record;
            }

            if (records.Count < PageSize)
            {
                yield break;
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new OneRosterException(OneRosterErrors.Unreachable, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new OneRosterException(OneRosterErrors.Unreachable, ex);
        }
    }
}

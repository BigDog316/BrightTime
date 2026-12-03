using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using BrightTime.Modules.Integrations.OneRoster;

namespace BrightTime.Modules.Integrations.EdFi;

/// <summary>Why an Ed-Fi sync stopped, as the codes <c>roster_sync_run.error</c> keeps: never the district's own words.</summary>
public static class EdFiErrors
{
    public const string Credentials = "edfi.credentials";
    public const string Token = "edfi.token";
    public const string Response = "edfi.response";
    public const string TooMany = "edfi.too_many";
    public const string Unreachable = "edfi.unreachable";

    /// <summary>The district hasn't set up the connection's API Profile for a resource, or hasn't given it to our client.</summary>
    public const string Profile = "edfi.profile";

    /// <summary><c>edfi.http_401</c> and so on.</summary>
    public static string Http(int status) => "edfi.http_" + status.ToString(CultureInfo.InvariantCulture);
}

/// <summary>An Ed-Fi sync that couldn't go on; <see cref="Exception.Message"/> is one of <see cref="EdFiErrors"/>.</summary>
public sealed class EdFiException : Exception
{
    public EdFiException()
    {
    }

    public EdFiException(string code)
        : base(code)
    {
    }

    public EdFiException(string code, Exception inner)
        : base(code, inner)
    {
    }

    /// <summary>The status the district answered with, when that's why it stopped.</summary>
    public HttpStatusCode? Status { get; init; }
}

/// <summary>
/// Reads a district's Ed-Fi ODS/API (D166). Ed-Fi has no field selection, so every read asks for
/// the connection's API Profile: a readable media type,
/// <c>application/vnd.ed-fi.{resource}.{profile}.readable+json</c>, that the district set up to
/// expose only the agreed fields. A page at a time (<c>offset</c>, <c>limit</c>); each record
/// comes back as it arrived, and deciding what to keep is the reader's. The base address is the
/// data root, up to and including <c>/data/v3</c> (and a school year, where the district has
/// one), under which resources sit at <c>/ed-fi/{resource}</c>.
/// </summary>
public sealed class EdFiClient(HttpClient http)
{
    public const int PageSize = 500;

    /// <summary>More than this many records in one resource is refused, not read: a county's district is far smaller.</summary>
    public const int MaxRecords = 200_000;

    /// <summary>Exchanges the client key and secret for an access token (OAuth 2 client credentials).</summary>
    public async Task<string> TokenAsync(OneRosterCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        using HttpRequestMessage request = new(HttpMethod.Post, credentials.TokenUrl)
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(credentials.ClientId) + ":" + Uri.EscapeDataString(credentials.ClientSecret))));
        using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new EdFiException(EdFiErrors.Token) { Status = response.StatusCode };
        }

        try
        {
            using JsonDocument doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("access_token", out JsonElement token) && token.ValueKind == JsonValueKind.String
                   && token.GetString() is { Length: > 0 } value
                ? value
                : throw new EdFiException(EdFiErrors.Token);
        }
        catch (JsonException ex)
        {
            throw new EdFiException(EdFiErrors.Token, ex);
        }
    }

    /// <summary>The readable media type of <paramref name="resource"/> (singular, as <c>studentSchoolAssociation</c>) under <paramref name="profile"/>.</summary>
    /// <remarks>Media types are case-insensitive (RFC 6838), so it's sent in lower case.</remarks>
    public static string MediaType(string resource, string profile)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(profile);
        return $"application/vnd.ed-fi.{resource}.{profile}.readable+json".ToLowerInvariant();
    }

    /// <summary>
    /// Every record of <paramref name="path"/> (<c>students</c>, <c>studentSchoolAssociations</c>,
    /// <c>contacts</c>, …) read through <paramref name="profile"/>, each one cloned from its page.
    /// <paramref name="resource"/> is its singular name, for the media type.
    /// </summary>
    public async IAsyncEnumerable<JsonElement> ReadAsync(
        Uri dataRoot, string token, string path, string resource, string profile,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        string root = dataRoot.AbsoluteUri.TrimEnd('/');
        string media = MediaType(resource, profile);
        for (int offset = 0; ; offset += PageSize)
        {
            if (offset >= MaxRecords)
            {
                throw new EdFiException(EdFiErrors.TooMany);
            }

            Uri page = new($"{root}/ed-fi/{path}?offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={PageSize}");
            using HttpRequestMessage request = new(HttpMethod.Get, page);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(media));
            using HttpResponseMessage response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotAcceptable or HttpStatusCode.UnsupportedMediaType)
            {
                throw new EdFiException(EdFiErrors.Profile) { Status = response.StatusCode };
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new EdFiException(EdFiErrors.Http((int)response.StatusCode)) { Status = response.StatusCode };
            }

            List<JsonElement> records = [];
            try
            {
                using JsonDocument doc = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    throw new EdFiException(EdFiErrors.Response);
                }

                foreach (JsonElement record in doc.RootElement.EnumerateArray())
                {
                    records.Add(record.Clone());
                }
            }
            catch (JsonException ex)
            {
                throw new EdFiException(EdFiErrors.Response, ex);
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
            throw new EdFiException(EdFiErrors.Unreachable, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new EdFiException(EdFiErrors.Unreachable, ex);
        }
    }
}

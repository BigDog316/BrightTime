using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrightTime.Modules.Integrations.OneRoster;

/// <summary>Why a sync of files over SFTP stopped (D170), as <c>roster_sync_run.error</c> keeps them: never the server's own words.</summary>
public static class RosterFileErrors
{
    /// <summary>The vault has no user name with a private key or password under the connection's name.</summary>
    public const string Credentials = "sftp.credentials";

    /// <summary>The server's host key isn't the one pinned on the connection: it may not be the district's.</summary>
    public const string HostKey = "sftp.host_key";

    /// <summary>The server refused the user name and key or password.</summary>
    public const string SignIn = "sftp.sign_in";

    public const string Unreachable = "sftp.unreachable";

    /// <summary>The folder isn't there, or the user may not read it.</summary>
    public const string Folder = "sftp.folder";

    /// <summary>No <c>.zip</c> file in the folder.</summary>
    public const string NoFile = "sftp.no_file";

    /// <summary>The newest file is older than <see cref="OneRosterFiles.MaxAge"/>: the district has stopped sending.</summary>
    public const string Stale = "sftp.stale";

    /// <summary>The file, or a file inside it, is larger than the sync takes.</summary>
    public const string TooBig = "sftp.too_big";

    public const string NotZip = "csv.not_zip";

    /// <summary>No <c>manifest.csv</c>, or not OneRoster 1.1 or 1.2.</summary>
    public const string Manifest = "csv.manifest";

    /// <summary>The manifest says a file the sync reads is a delta: only bulk files are read.</summary>
    public const string Delta = "csv.delta";

    public const string NoUsers = "csv.no_users";

    /// <summary>A file the sync reads lacks a column it needs.</summary>
    public const string Columns = "csv.columns";

    /// <summary>A quote out of place: every later column would shift.</summary>
    public const string Quoting = "csv.quoting";
}

/// <summary>A sync of files that couldn't go on; <see cref="Exception.Message"/> is one of <see cref="RosterFileErrors"/>.</summary>
public sealed class RosterFileException : Exception
{
    public RosterFileException()
    {
    }

    public RosterFileException(string code)
        : base(code)
    {
    }

    public RosterFileException(string code, Exception inner)
        : base(code, inner)
    {
    }
}

/// <summary>
/// How a connection signs in to a district's file server (D170), held in the vault under the
/// connection's <c>credential_ref</c> as <c>{"username": "…", "private_key": "-----BEGIN …"}</c>
/// (with <c>"passphrase"</c> if the key has one) or <c>{"username": "…", "password": "…"}</c>.
/// A key is used over a password when both are there.
/// </summary>
public sealed record SftpCredentials(string UserName, string? PrivateKey, string? Passphrase, string? Password)
{
    /// <summary>Reads the vault's text, or null when there's no user name, or neither a key nor a password.</summary>
    public static SftpCredentials? TryParse(string secret)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(secret);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? Text(string name) =>
                root.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

            string? user = Text("username")?.Trim(), key = Text("private_key"), password = Text("password");
            return string.IsNullOrEmpty(user) || (key is null && password is null) ? null : new SftpCredentials(user, key, Text("passphrase"), password);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Never the key, passphrase or password.</summary>
    public override string ToString() => $"SftpCredentials {{ UserName = {UserName} }}";
}

/// <summary>
/// A file server's host key, pinned on the connection (D170) as its SHA-256 fingerprint the way
/// <c>ssh-keygen -l</c> prints it: <c>SHA256:</c> and 43 characters of unpadded base64.
/// </summary>
public static partial class HostKeys
{
    public const string Prefix = "SHA256:";

    /// <summary>
    /// The fingerprint as kept, from what an organiser pasted (with or without <c>SHA256:</c>, with
    /// or without padding), or null when it isn't a SHA-256 fingerprint.
    /// </summary>
    public static string? Normalise(string? value)
    {
        string? v = value?.Trim();
        if (string.IsNullOrEmpty(v))
        {
            return null;
        }

        if (v.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            v = v[Prefix.Length..];
        }

        v = v.TrimEnd('=');
        if (!Base64().IsMatch(v))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(v + "=").Length == 32 ? Prefix + v : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether the key a server presented, as SSH.NET gives its fingerprint (no prefix), is the one pinned.</summary>
    public static bool Matches(string pinned, string? presented) =>
        presented is not null && Normalise(presented) is { } p && string.Equals(pinned, p, StringComparison.Ordinal);

    [GeneratedRegex("^[A-Za-z0-9+/]{43}$", RegexOptions.CultureInvariant)]
    private static partial Regex Base64();
}

/// <summary>The newest roster file in a district's folder, held in a temporary file deleted when this is disposed.</summary>
public sealed class RosterDropFile(string name, DateTimeOffset modifiedAt, Stream content) : IAsyncDisposable
{
    public string Name { get; } = name;

    public DateTimeOffset ModifiedAt { get; } = modifiedAt;

    /// <summary>Seekable, at its start.</summary>
    public Stream Content { get; } = content;

    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>Where a district leaves its roster files (D170): an SFTP folder, in production.</summary>
public interface IRosterFileDrop
{
    /// <summary>
    /// The newest <c>.zip</c> in <paramref name="folder"/> (<c>sftp://host[:port]/path</c>), from a
    /// server whose host key is <paramref name="hostKey"/>; throws <see cref="RosterFileException"/>.
    /// </summary>
    Task<RosterDropFile> FetchNewestAsync(Uri folder, SftpCredentials credentials, string hostKey, CancellationToken cancellationToken);
}

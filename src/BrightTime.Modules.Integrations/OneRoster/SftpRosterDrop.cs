using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace BrightTime.Modules.Integrations.OneRoster;

/// <summary>
/// A district's file drop over SFTP (D170), through SSH.NET. Trusts the server only if its host
/// key's SHA-256 fingerprint is the one pinned on the connection; signs in with a private key (or a
/// password); takes the newest <c>.zip</c> in the folder, not its subfolders, into a temporary file
/// that's deleted when it's closed. It only reads: nothing is moved, renamed or deleted on the
/// district's server.
/// </summary>
public sealed partial class SftpRosterDrop(ILogger<SftpRosterDrop> logger) : IRosterFileDrop
{
    /// <summary>The largest file taken: a county's roster zips to a few megabytes.</summary>
    public const long MaxZipBytes = 256L * 1024 * 1024;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<RosterDropFile> FetchNewestAsync(Uri folder, SftpCredentials credentials, string hostKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostKey);
        string path = Uri.UnescapeDataString(folder.AbsolutePath) is { Length: > 0 } p ? p : "/";
        int port = folder.Port > 0 ? folder.Port : 22;

        using PrivateKeyFile? key = credentials.PrivateKey is { } text ? Key(text, credentials.Passphrase) : null;
        AuthenticationMethod method = key is not null
            ? new PrivateKeyAuthenticationMethod(credentials.UserName, key)
            : new PasswordAuthenticationMethod(credentials.UserName, credentials.Password ?? "");
        ConnectionInfo info = new(folder.IdnHost, port, credentials.UserName, method) { Timeout = Timeout };
        using SftpClient client = new(info) { OperationTimeout = Timeout };
        bool refusedKey = false;
        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = HostKeys.Matches(hostKey, e.FingerPrintSHA256);
            refusedKey = !e.CanTrust;
        };

        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (refusedKey && ex is not OperationCanceledException)
        {
            LogHostKey(logger, folder.IdnHost);
            throw new RosterFileException(RosterFileErrors.HostKey, ex);
        }
        catch (SshAuthenticationException ex)
        {
            throw new RosterFileException(RosterFileErrors.SignIn, ex);
        }
        catch (Exception ex) when (ex is SshException or SocketException or ProxyException or TimeoutException or IOException)
        {
            throw new RosterFileException(RosterFileErrors.Unreachable, ex);
        }

        ISftpFile? newest = null;
        try
        {
            await foreach (ISftpFile file in client.ListDirectoryAsync(path, cancellationToken).ConfigureAwait(false))
            {
                if (file.IsRegularFile && file.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && (newest is null || file.LastWriteTimeUtc > newest.LastWriteTimeUtc
                        || (file.LastWriteTimeUtc == newest.LastWriteTimeUtc && string.CompareOrdinal(file.Name, newest.Name) > 0)))
                {
                    newest = file;
                }
            }
        }
        catch (Exception ex) when (ex is SftpPathNotFoundException or SftpPermissionDeniedException)
        {
            throw new RosterFileException(RosterFileErrors.Folder, ex);
        }
        catch (Exception ex) when (ex is SshException or SocketException or TimeoutException or IOException)
        {
            throw new RosterFileException(RosterFileErrors.Unreachable, ex);
        }

        if (newest is null)
        {
            throw new RosterFileException(RosterFileErrors.NoFile);
        }

        if (newest.Length > MaxZipBytes)
        {
            throw new RosterFileException(RosterFileErrors.TooBig);
        }

#pragma warning disable CA2000 // The file goes to the caller inside RosterDropFile, or is disposed (and so deleted) in the finally below.
        FileStream? temp = new(
            Path.Combine(Path.GetTempPath(), "brighttime-roster-" + Guid.NewGuid().ToString("N") + ".zip"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
#pragma warning restore CA2000
        try
        {
            await using (CappedWriteStream capped = new(temp, MaxZipBytes))
            {
                await client.DownloadFileAsync(newest.FullName, capped, cancellationToken).ConfigureAwait(false);
            }

            temp.Position = 0;
            RosterDropFile taken = new(newest.Name, new DateTimeOffset(DateTime.SpecifyKind(newest.LastWriteTimeUtc, DateTimeKind.Utc)), temp);
            temp = null;
            return taken;
        }
        catch (Exception ex) when (ex is SftpPathNotFoundException or SftpPermissionDeniedException)
        {
            throw new RosterFileException(RosterFileErrors.Folder, ex);
        }
        catch (Exception ex) when (ex is SshException or SocketException or TimeoutException or IOException)
        {
            throw new RosterFileException(RosterFileErrors.Unreachable, ex);
        }
        finally
        {
            if (temp is not null)
            {
                await temp.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The vault's private key, or <see cref="RosterFileErrors.Credentials"/> when it can't be read.
    /// A key whose line breaks were kept as <c>\n</c> (as an environment variable often has it) is
    /// read as if they were line breaks: a PEM key has no backslashes of its own.
    /// </summary>
    private static PrivateKeyFile Key(string text, string? passphrase)
    {
        try
        {
            using MemoryStream stream = new(Encoding.UTF8.GetBytes(text.Replace("\\n", "\n", StringComparison.Ordinal)));
            return string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);
        }
        catch (Exception ex) when (ex is SshException or ArgumentException or InvalidOperationException or FormatException or NotSupportedException)
        {
            throw new RosterFileException(RosterFileErrors.Credentials, ex);
        }
    }

    [LoggerMessage(EventId = 5303, Level = LogLevel.Warning, Message = "The file server {Host} presented a host key that isn't the one pinned on its district connection.")]
    private static partial void LogHostKey(ILogger logger, string host);

    /// <summary>A write-only stream that refuses more than a set number of bytes, leaving the stream under it open.</summary>
    private sealed class CappedWriteStream(Stream inner, long cap) : Stream
    {
        private long _written;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _written;

        public override long Position { get => _written; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Count(buffer.Length);
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Count(buffer.Length);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private void Count(int n)
        {
            _written += n;
            if (_written > cap)
            {
                throw new RosterFileException(RosterFileErrors.TooBig);
            }
        }
    }
}

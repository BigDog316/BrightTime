using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BrightTime.Migrate;

/// <summary>
/// One file in <c>db/migrations</c>: <c>NNNN-name.sql</c>, numbered from 0000 with no gaps.
/// </summary>
/// <param name="Version">The number in its name.</param>
/// <param name="Name">The file name, which the journal keeps.</param>
/// <param name="Sql">The text that runs: without a byte-order mark, with LF line endings.</param>
/// <param name="Checksum">SHA-256 of <paramref name="Sql"/> as UTF-8, in lower-case hex.</param>
/// <param name="InTransaction">
/// False when the first line is <c>-- migrate:no-transaction</c>, for a statement PostgreSQL
/// won't run inside a transaction, such as <c>create index concurrently</c>.
/// </param>
internal sealed record MigrationFile(int Version, string Name, string Sql, string Checksum, bool InTransaction)
{
    /// <summary>The first line that marks a file to run outside a transaction.</summary>
    public const string NoTransactionMarker = "-- migrate:no-transaction";

    /// <summary>Reads a file's text as the migrator runs and records it.</summary>
    public static MigrationFile From(int version, string name, string text)
    {
        string sql = Normalise(text);
        string checksum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
        string first = sql.Split('\n', 2)[0].Trim();
        return new MigrationFile(version, name, sql, checksum, !string.Equals(first, NoTransactionMarker, StringComparison.Ordinal));
    }

    /// <summary>
    /// Drops a byte-order mark and makes every line ending LF. A Windows checkout writes CRLF
    /// where Linux writes LF; without this the same file would have two checksums.
    /// </summary>
    public static string Normalise(string text) =>
        text.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}

/// <summary>Reads a folder of migrations and refuses one that isn't in order.</summary>
internal static partial class MigrationFiles
{
    [GeneratedRegex(@"^(?<version>[0-9]{4})-[a-z0-9]+(?:-[a-z0-9]+)*\.sql$", RegexOptions.CultureInvariant)]
    private static partial Regex FileName();

    /// <summary>
    /// Every <c>.sql</c> file in <paramref name="directory"/>, in order. Refuses a name that
    /// isn't <c>NNNN-lower-case-words.sql</c>, two files with one number, and a gap, so a
    /// misnamed file is never skipped and two branches that took the same number can't both
    /// merge. Each file is split into statements here too, so one the runner can't split is
    /// refused before anything runs.
    /// </summary>
    public static IReadOnlyList<MigrationFile> Load(string directory)
    {
        if (!Directory.Exists(directory))
        {
            throw new MigrationRefusedException($"There's no migrations folder at {directory}.");
        }

        List<MigrationFile> files = [];
        foreach (string path in Directory.GetFiles(directory).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            if (!name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Match match = FileName().Match(name);
            if (!match.Success)
            {
                throw new MigrationRefusedException($"{name} isn't named NNNN-lower-case-words.sql, so it can't be put in order.");
            }

            int version = int.Parse(match.Groups["version"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            MigrationFile file = MigrationFile.From(version, name, File.ReadAllText(path, Encoding.UTF8));
            try
            {
                // Split now, so a file the runner can't split stops the run before any file runs.
                _ = SqlStatements.Split(file.Sql);
            }
            catch (MigrationRefusedException ex)
            {
                throw new MigrationRefusedException($"{name}: {ex.Message}", ex);
            }

            files.Add(file);
        }

        if (files.Count == 0)
        {
            throw new MigrationRefusedException($"There are no migrations in {directory}.");
        }

        files.Sort((a, b) => a.Version.CompareTo(b.Version));
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].Version != i)
            {
                MigrationFile? twin = files.FirstOrDefault(f => f.Version == files[i].Version && !ReferenceEquals(f, files[i]));
                throw new MigrationRefusedException(twin is not null
                    ? $"{twin.Name} and {files[i].Name} have the same number. Renumber the newer one."
                    : $"Migration {i:D4} is missing: the numbers must run from 0000 with no gaps, and {files[i].Name} comes next.");
            }
        }

        return files;
    }
}

/// <summary>A run that stopped before changing anything, and why.</summary>
internal sealed class MigrationRefusedException : Exception
{
    public MigrationRefusedException(string message) : base(message)
    {
    }

    public MigrationRefusedException()
    {
    }

    public MigrationRefusedException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// A migration PostgreSQL refused. The journal doesn't list it, and its transaction was rolled
/// back; a file run without one may have done part of its work.
/// </summary>
internal sealed class MigrationFailedException : Exception
{
    public MigrationFailedException(string name, int? line, Exception innerException)
        : base(line is { } l ? $"{name} failed at line {l}: {innerException.Message}" : $"{name} failed: {innerException.Message}", innerException)
    {
        Name = name;
        Line = line;
    }

    public MigrationFailedException()
    {
        Name = string.Empty;
    }

    public MigrationFailedException(string message) : base(message)
    {
        Name = string.Empty;
    }

    public MigrationFailedException(string message, Exception innerException) : base(message, innerException)
    {
        Name = string.Empty;
    }

    /// <summary>The file that failed.</summary>
    public string Name { get; }

    /// <summary>The line PostgreSQL pointed at, when it pointed at one.</summary>
    public int? Line { get; }
}

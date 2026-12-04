using System.Globalization;
using System.IO.Compression;
using System.Text;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Time;

namespace BrightTime.Modules.Integrations.OneRoster;

/// <summary>
/// OneRoster files over SFTP (D170): the newest zip a district left in its folder, read as
/// OneRoster 1.1 or 1.2 CSV and matched as the API's are. A file older than <see cref="MaxAge"/>
/// isn't read, so a district that stops sending doesn't keep old grades and schools alive.
/// </summary>
public sealed class OneRosterFiles(IRosterFileDrop drop, IClock clock)
{
    /// <summary>A weekly export a day late still counts; anything older means the district stopped.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(8);

    internal async Task<RosterRead> ReadAsync(
        DistrictConnectionRow row, SftpCredentials? credentials, HashSet<string> allowed, IReadOnlyList<SchoolEntry> ours, HashSet<string> dropped,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (credentials is null)
        {
            throw new RosterFileException(RosterFileErrors.Credentials);
        }

        string hostKey = row.HostKey ?? throw new RosterFileException(RosterFileErrors.HostKey);
        await using RosterDropFile file = await drop.FetchNewestAsync(new Uri(row.BaseUrl!), credentials, hostKey, ct).ConfigureAwait(false);
        if (clock.UtcNow - file.ModifiedAt > MaxAge)
        {
            throw new RosterFileException(RosterFileErrors.Stale);
        }

        return OneRosterCsv.Read(file.Content, allowed, ours, dropped);
    }
}

/// <summary>
/// Reads a OneRoster 1.1 or 1.2 CSV bulk export (D170): <c>manifest.csv</c>, <c>users.csv</c>, and
/// <c>roles.csv</c> (1.2) or the users' <c>role</c> column (1.1); <c>demographics.csv</c> for days
/// of birth and <c>orgs.csv</c> for schools, only when the agreement allows them. A student is a
/// user with the student role; a guardian one with the parent or guardian role and an address.
/// </summary>
/// <remarks>
/// Files are read a record at a time and only what's used is kept. A student's or guardian's
/// column that carries a value the sync doesn't use is named in the run as
/// <c>students.{column}</c> or <c>guardians.{column}</c> and dropped; so is
/// <c>demographics.{column}</c>; people with other roles as <c>others.{role}</c>; and a file about
/// people that isn't read at all, such as <c>enrollments</c>, by its name. Delta files aren't read.
/// </remarks>
internal static class OneRosterCsv
{
    /// <summary>The most a single file in the zip may unpack to: a zip that claims small and unpacks huge stops here.</summary>
    public const long MaxUnpackedBytes = 1L << 30;

    /// <summary>Columns that say nothing about anyone: the record's id and state, and whether an account is switched on.</summary>
    private static readonly string[] Metadata = ["sourcedId", "status", "dateLastModified", "enabledUser"];

    private static readonly string[] GuardianRoles = ["parent", "guardian"];

    /// <summary>Files about people, named when they're there and not read.</summary>
    private static readonly string[] AboutPeople = ["demographics", "enrollments", "results", "userProfiles", "userResources"];

    public static RosterRead Read(Stream zip, HashSet<string> allowed, IReadOnlyList<SchoolEntry> ours, HashSet<string> dropped)
    {
        ArgumentNullException.ThrowIfNull(zip);
        ArgumentNullException.ThrowIfNull(allowed);
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new RosterFileException(RosterFileErrors.NotZip, ex);
        }

        using (archive)
        {
            Dictionary<string, ZipArchiveEntry> files = new(StringComparer.OrdinalIgnoreCase);
            foreach (ZipArchiveEntry e in archive.Entries)
            {
                if (!e.FullName.Contains('/', StringComparison.Ordinal) && !e.FullName.Contains('\\', StringComparison.Ordinal)
                    && e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    files[e.Name[..^4]] = e;
                }
            }

            Dictionary<string, string> manifest = Manifest(files);
            string version = manifest.GetValueOrDefault("oneroster.version") ?? "";
            if (version is not ("1.1" or "1.2"))
            {
                throw new RosterFileException(RosterFileErrors.Manifest);
            }

            bool grade = allowed.Contains("grade"), school = allowed.Contains("school"), birthday = allowed.Contains("date_of_birth"),
                status = allowed.Contains("enrollment_status");
            List<string> reading = ["users", "roles"];
            if (birthday)
            {
                reading.Add("demographics");
            }

            if (school)
            {
                reading.Add("orgs");
            }

            foreach (string name in reading)
            {
                if (string.Equals(manifest.GetValueOrDefault("file." + name), "delta", StringComparison.OrdinalIgnoreCase))
                {
                    throw new RosterFileException(RosterFileErrors.Delta);
                }
            }

            if (!files.TryGetValue("users", out ZipArchiveEntry? usersFile)
                || string.Equals(manifest.GetValueOrDefault("file.users"), "absent", StringComparison.OrdinalIgnoreCase))
            {
                throw new RosterFileException(RosterFileErrors.NoUsers);
            }

            // Roles (1.2): each user's roles, and a student's school from their primary student role.
            Dictionary<string, HashSet<string>>? roles = null;
            Dictionary<string, string> roleSchools = new(StringComparer.Ordinal);
            if (files.TryGetValue("roles", out ZipArchiveEntry? rolesFile))
            {
                roles = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                Dictionary<string, bool> primary = new(StringComparer.Ordinal);
                foreach (CsvRow r in Rows(rolesFile, ["userSourcedId", "role"]))
                {
                    if (r["userSourcedId"] is not { } user || r["role"] is not { } role || IsDeleted(r))
                    {
                        continue;
                    }

                    (roles.TryGetValue(user, out HashSet<string>? set) ? set : roles[user] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(role);
                    bool isPrimary = string.Equals(r["roleType"], "primary", StringComparison.OrdinalIgnoreCase);
                    if (string.Equals(role, "student", StringComparison.OrdinalIgnoreCase) && r["orgSourcedId"] is { } org
                        && (!roleSchools.ContainsKey(user) || (isPrimary && !primary.GetValueOrDefault(user))))
                    {
                        roleSchools[user] = org;
                        primary[user] = isPrimary;
                    }
                }
            }

            // Users: students, and the guardians' addresses.
            HashSet<string> studentUses = new(StringComparer.OrdinalIgnoreCase) { "givenName", "familyName", "agentSourcedIds", "role" };
            if (grade)
            {
                studentUses.Add("grades");
            }

            if (school)
            {
                studentUses.UnionWith(["primaryOrgSourcedId", "orgSourcedIds"]);
            }

            if (status)
            {
                studentUses.Add("enabledUser");
            }

            HashSet<string> guardianUses = new(StringComparer.OrdinalIgnoreCase) { "email", "role" };
            string[] required = roles is null ? ["sourcedId", "givenName", "familyName", "role"] : ["sourcedId", "givenName", "familyName"];
            List<RosterStudent> students = [];
            Dictionary<string, string> agentEmails = new(StringComparer.Ordinal);
            foreach (CsvRow r in Rows(usersFile, required))
            {
                if (r["sourcedId"] is not { } id)
                {
                    continue;
                }

                HashSet<string> theirs = roles is not null
                    ? roles.GetValueOrDefault(id) ?? []
                    : r["role"] is { } one ? new HashSet<string>([one], StringComparer.OrdinalIgnoreCase) : [];
                if (theirs.Contains("student"))
                {
                    r.Drop("students", studentUses, dropped);
                    string? schoolRef = school ? r["primaryOrgSourcedId"] ?? roleSchools.GetValueOrDefault(id) ?? List(r["orgSourcedIds"]).FirstOrDefault() : null;
                    students.Add(new RosterStudent(
                        id, r["givenName"], r["familyName"], grade ? List(r["grades"]).Select(RosterSync.Grade).FirstOrDefault(g => g is not null) : null,
                        schoolRef, List(r["agentSourcedIds"]), !status || IsActive(r)));
                }
                else if (theirs.Overlaps(GuardianRoles))
                {
                    r.Drop("guardians", guardianUses, dropped);
                    if (r["email"] is { } email && !IsDeleted(r))
                    {
                        agentEmails[id] = email;
                    }
                }
                else
                {
                    foreach (string role in theirs)
                    {
                        dropped.Add("others." + Label(role));
                    }
                }
            }

            HashSet<string> named = new(students.SelectMany(s => s.AgentIds), StringComparer.Ordinal);
            agentEmails = agentEmails.Where(a => named.Contains(a.Key)).ToDictionary(StringComparer.Ordinal);

            // Days of birth, for the students read.
            Dictionary<string, DateOnly> birthdays = new(StringComparer.Ordinal);
            if (birthday && files.TryGetValue("demographics", out ZipArchiveEntry? demographicsFile))
            {
                HashSet<string> studentIds = new(students.Select(s => s.SourcedId), StringComparer.Ordinal);
                HashSet<string> uses = new(StringComparer.OrdinalIgnoreCase) { "birthDate" };
                foreach (CsvRow r in Rows(demographicsFile, ["sourcedId"]))
                {
                    if (r["sourcedId"] is not { } id || !studentIds.Contains(id))
                    {
                        continue;
                    }

                    r.Drop("demographics", uses, dropped);
                    if (DateOnly.TryParseExact(r["birthDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
                    {
                        birthdays[id] = day;
                    }
                }
            }

            // The district's schools found among the county's.
            Dictionary<string, Guid> schools = new(StringComparer.Ordinal);
            if (school && files.TryGetValue("orgs", out ZipArchiveEntry? orgsFile))
            {
                foreach (CsvRow r in Rows(orgsFile, ["sourcedId", "name", "type"]))
                {
                    if (r["sourcedId"] is { } id && string.Equals(r["type"], "school", StringComparison.OrdinalIgnoreCase) && !IsDeleted(r)
                        && RosterSync.SchoolFor(ours, r["identifier"], r["name"]) is { } ourSchool)
                    {
                        schools[id] = ourSchool;
                    }
                }
            }

            // Files about people that weren't read at all.
            foreach (string name in AboutPeople)
            {
                if (!reading.Contains(name, StringComparer.Ordinal) && files.TryGetValue(name, out ZipArchiveEntry? unread) && HasRecords(unread))
                {
                    dropped.Add(name);
                }
            }

            return new RosterRead(students, agentEmails, birthdays, schools);
        }
    }

    private static Dictionary<string, string> Manifest(Dictionary<string, ZipArchiveEntry> files)
    {
        if (!files.TryGetValue("manifest", out ZipArchiveEntry? entry))
        {
            throw new RosterFileException(RosterFileErrors.Manifest);
        }

        Dictionary<string, string> manifest = new(StringComparer.OrdinalIgnoreCase);
        foreach (CsvRow r in Rows(entry, ["propertyName", "value"]))
        {
            if (r["propertyName"] is { } key && r["value"] is { } value)
            {
                manifest[key] = value;
            }
        }

        return manifest;
    }

    private static bool IsDeleted(CsvRow r) => string.Equals(r["status"], "tobedeleted", StringComparison.OrdinalIgnoreCase);

    /// <summary>Bulk files leave <c>status</c> empty; a user switched off is <c>enabledUser</c> false.</summary>
    private static bool IsActive(CsvRow r) =>
        !IsDeleted(r) && !string.Equals(r["enabledUser"], "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>A comma-separated list inside one column, such as a student's grades or agents.</summary>
    private static string[] List(string? value) =>
        value is null ? [] : [.. value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>A role or column name as a run may name it: letters, digits and underscores, up to 40.</summary>
    internal static string Label(string value)
    {
        string clean = new([.. value.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(40)]);
        return clean.Length > 0 ? clean : "unnamed";
    }

    private static bool HasRecords(ZipArchiveEntry entry)
    {
        using StreamReader reader = Open(entry);
        using IEnumerator<string[]> records = RosterCsv.Records(reader).GetEnumerator();
        return records.MoveNext() && records.MoveNext();
    }

    private static StreamReader Open(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxUnpackedBytes)
        {
            throw new RosterFileException(RosterFileErrors.TooBig);
        }

        return new StreamReader(new CappedReadStream(entry.Open(), MaxUnpackedBytes), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
    }

    /// <summary>The file's records after its header, refused if a column in <paramref name="required"/> isn't in the header.</summary>
    private static IEnumerable<CsvRow> Rows(ZipArchiveEntry entry, string[] required)
    {
        using StreamReader reader = Open(entry);
        Dictionary<string, int>? columns = null;
        foreach (string[] record in RosterCsv.Records(reader))
        {
            if (columns is null)
            {
                columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < record.Length; i++)
                {
                    columns.TryAdd(record[i].Trim(), i);
                }

                if (required.Any(c => !columns.ContainsKey(c)))
                {
                    throw new RosterFileException(RosterFileErrors.Columns);
                }

                continue;
            }

            yield return new CsvRow(columns, record);
        }
    }

    /// <summary>One record, by column name; a value is trimmed, and empty is null.</summary>
    private sealed class CsvRow(Dictionary<string, int> columns, string[] fields)
    {
        public string? this[string column] =>
            columns.TryGetValue(column, out int i) && i < fields.Length && fields[i].Trim() is { Length: > 0 } v ? v : null;

        /// <summary>Names every column with a value that's neither metadata nor in <paramref name="uses"/>, as <c>{prefix}.{column}</c>.</summary>
        public void Drop(string prefix, HashSet<string> uses, HashSet<string> dropped)
        {
            foreach ((string name, int i) in columns)
            {
                if (i < fields.Length && fields[i].Trim().Length > 0 && !uses.Contains(name)
                    && !Metadata.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    dropped.Add(prefix + "." + Label(name));
                }
            }
        }
    }

    /// <summary>A read-only stream that refuses to give more than a set number of bytes.</summary>
    private sealed class CappedReadStream(Stream inner, long cap) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = inner.Read(buffer);
            _read += n;
            return _read > cap ? throw new RosterFileException(RosterFileErrors.TooBig) : n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// An RFC 4180 reader that yields one record at a time (D170). Strict about quoting, since a quote
/// out of place shifts every later column: a quote inside an unquoted field, anything but a comma or
/// line end after a closing quote, or a file that ends inside quotes is <see cref="RosterFileErrors.Quoting"/>.
/// Blank lines aren't records.
/// </summary>
internal static class RosterCsv
{
    public static IEnumerable<string[]> Records(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        List<string> fields = [];
        StringBuilder field = new();
        bool quoted = false, afterQuote = false, any = false;
        int c;
        while ((c = reader.Read()) != -1)
        {
            char ch = (char)c;
            if (quoted)
            {
                if (ch != '"')
                {
                    field.Append(ch);
                }
                else if (reader.Peek() == '"')
                {
                    reader.Read();
                    field.Append('"');
                }
                else
                {
                    quoted = false;
                    afterQuote = true;
                }

                continue;
            }

            switch (ch)
            {
                case '"' when field.Length == 0 && !afterQuote:
                    quoted = true;
                    any = true;
                    break;
                case '"':
                    throw new RosterFileException(RosterFileErrors.Quoting);
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    afterQuote = false;
                    any = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    fields.Add(field.ToString());
                    field.Clear();
                    afterQuote = false;
                    if (any || fields.Exists(f => f.Length > 0))
                    {
                        yield return [.. fields];
                    }

                    fields.Clear();
                    any = false;
                    break;
                default:
                    if (afterQuote)
                    {
                        throw new RosterFileException(RosterFileErrors.Quoting);
                    }

                    field.Append(ch);
                    any = true;
                    break;
            }
        }

        if (quoted)
        {
            throw new RosterFileException(RosterFileErrors.Quoting);
        }

        if (any || field.Length > 0)
        {
            fields.Add(field.ToString());
            yield return [.. fields];
        }
    }
}

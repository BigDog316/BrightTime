using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Rights;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;

namespace BrightTime.Api.Me;

/// <summary>
/// Makes a person's copy of their data (D163): every module's section (<see cref="ISubjectData"/>)
/// as a JSON file, the files that go with them, D96's record of who else saw or changed their
/// records, and a README saying what's there and what's left out. Made at once, here, because
/// only a host that runs every module can make it; kept by <see cref="SubjectRequests"/> for
/// whoever asked.
/// </summary>
public sealed class SubjectCopies(
    IEnumerable<ISubjectData> modules, RecordLog log, SubjectRequests requests, ITenantContext tenant, IClock clock)
{
    /// <summary>The most entries of the record log a copy carries; the app shows the rest.</summary>
    public const int MaxLogEntries = 5000;

    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Makes and keeps a copy of the asker's own data, or a child profile's for a guardian.</summary>
    public async Task<Result<SubjectRequestView>> MakeAsync(UserId requester, Guid? childId, CancellationToken cancellationToken = default)
    {
        Result<UserId> subject = await requests.SubjectForAsync(requester, childId, cancellationToken).ConfigureAwait(false);
        if (!subject.IsSuccess)
        {
            return Result<SubjectRequestView>.Failure(subject.Error);
        }

        Result allowed = await requests.CanCopyAsync(subject.Value, requester, cancellationToken).ConfigureAwait(false);
        if (!allowed.IsSuccess)
        {
            return Result<SubjectRequestView>.Failure(allowed.Error);
        }

        byte[] copy = await ZipAsync(subject.Value, requester, cancellationToken).ConfigureAwait(false);
        return Result<SubjectRequestView>.Success(await requests.RecordCopyAsync(subject.Value, requester, copy, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The copy itself.</summary>
    public async Task<byte[]> ZipAsync(UserId subject, UserId requester, CancellationToken cancellationToken = default)
    {
        List<SubjectSection> sections = [];
        foreach (ISubjectData module in modules.OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            sections.Add(await module.CollectAsync(subject, cancellationToken).ConfigureAwait(false));
        }

        List<RecordLogEntry> entries = await RecordLogAsync(subject, requester, cancellationToken).ConfigureAwait(false);

        using MemoryStream buffer = new();
        using (ZipArchive zip = new(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            List<string> written = [];
            foreach (SubjectSection section in sections)
            {
                bool empty = section.Records.All(r => r.Value is JsonArray { Count: 0 });
                if (empty && section.Files.Count == 0)
                {
                    continue;
                }

                await WriteAsync(zip, section.Name + ".json", section.Records.ToJsonString(Indented), cancellationToken).ConfigureAwait(false);
                written.Add(section.Name);
                foreach (SubjectFile file in section.Files)
                {
                    await using Stream entry = await zip.CreateEntry(file.Path, CompressionLevel.NoCompression).OpenAsync(cancellationToken).ConfigureAwait(false);
                    await entry.WriteAsync(file.Bytes, cancellationToken).ConfigureAwait(false);
                }
            }

            await WriteAsync(zip, "record-log.json", JsonSerializer.Serialize(entries, Indented), cancellationToken).ConfigureAwait(false);
            await WriteAsync(zip, "README.txt", Readme(subject, requester, written, sections, entries.Count), cancellationToken).ConfigureAwait(false);
        }

        return buffer.ToArray();
    }

    private async Task<List<RecordLogEntry>> RecordLogAsync(UserId subject, UserId requester, CancellationToken ct)
    {
        List<RecordLogEntry> entries = [];
        string? older = null;
        do
        {
            RecordLogPage page;
            if (subject == requester)
            {
                page = await log.MineAsync(subject, older, ct).ConfigureAwait(false);
            }
            else
            {
                Result<RecordLogPage> child = await log.ChildAsync(requester, subject, older, ct).ConfigureAwait(false);
                if (!child.IsSuccess)
                {
                    break;
                }

                page = child.Value;
            }

            entries.AddRange(page.Entries);
            older = page.Older;
        }
        while (older is not null && entries.Count < MaxLogEntries);

        return entries;
    }

    private string Readme(UserId subject, UserId requester, List<string> written, List<SubjectSection> sections, int logEntries)
    {
        DateTimeOffset now = clock.UtcNow;
        string made = TimeZoneInfo.ConvertTime(now, tenant.TimeZone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        StringBuilder text = new();
        text.AppendLine("BrightTime: a copy of the data kept about you").AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Made {made} ({tenant.TimeZone.Id}).");
        if (subject != requester)
        {
            text.AppendLine("This copy is about a child profile in your care, made at your request as their guardian.");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"It can be downloaded for {SubjectRequests.AvailableDays} days, then it's removed.").AppendLine();
        text.AppendLine("Files:");
        foreach (string name in written)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {name}.json");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"  record-log.json: each time someone else looked at or changed your records ({logEntries} entries{(logEntries >= MaxLogEntries ? ", the newest; the app shows the rest" : "")}).");
        if (sections.Any(s => s.Files.Count > 0))
        {
            text.AppendLine("  pictures/: pictures you added, as kept.");
        }

        text.AppendLine();
        text.AppendLine("Each .json file holds lists of records, as the platform keeps them. Times are in UTC.");
        text.AppendLine("An id links records within this copy (an enrolment's id is on its attendance, for example).");
        text.AppendLine("Encrypted details, such as names, dates of birth and support needs, are decrypted for you.").AppendLine();
        text.AppendLine("Left out on purpose:");
        text.AppendLine("  - other people's account ids, and anything a young person other than you wrote;");
        text.AppendLine("  - sign-in secrets: passwords, keys, tokens and codes;");
        text.AppendLine("  - records of work staff did for an organisation or the county;");
        text.AppendLine("  - anything that could put a young person at risk if it were shown;");
        text.AppendLine("  - the county's statistics, which are pseudonymous and can't be traced back to anyone.");
        foreach (string note in sections.SelectMany(s => s.Notes))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  - {note}");
        }

        text.AppendLine();
        text.AppendLine("If something is wrong, ask for it to be corrected from the same place you asked for this copy.");
        return text.ToString();
    }

    private static async Task WriteAsync(ZipArchive zip, string name, string text, CancellationToken ct)
    {
        await using Stream entry = await zip.CreateEntry(name, CompressionLevel.Optimal).OpenAsync(ct).ConfigureAwait(false);
        await entry.WriteAsync(new UTF8Encoding(false).GetBytes(text), ct).ConfigureAwait(false);
    }
}

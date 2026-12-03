using System.Globalization;
using System.Net;
using System.Text.Json;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Integrations.OneRoster;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Time;

namespace BrightTime.Modules.Integrations.EdFi;

/// <summary>
/// Reads an Ed-Fi district's roster for the sync (D166), through the connection's API Profile,
/// into what the matching needs; the rest of the run (matching, filling in, remembering, retention)
/// is the OneRoster sync's (D160, D161).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>students</c>: the unique id, first name and last surname, and the day of birth when the
/// agreement allows it.</item>
/// <item><c>studentSchoolAssociations</c>, when grade, school or enrolment status is allowed: the
/// student's current enrolment (begun by today and, when its end can be read, not ended), its
/// school and its entry grade.</item>
/// <item>Guardians: <c>contacts</c> and <c>studentContactAssociations</c> (Data Standard 5), or
/// <c>parents</c> and <c>studentParentAssociations</c> where the API has no contacts (Data
/// Standard 4). Only a legal guardian, or a mother, father, parent or guardian, can match a
/// student; an emergency contact never does. Each of their email addresses is tried.</item>
/// <item><c>schools</c>, when school is allowed: matched to the county's by NCES id, else by
/// name. A school's own record isn't anyone's personal data, so its other fields aren't named.</item>
/// </list>
/// Anything else a student, enrolment or guardian record carries (beyond the resource's id and
/// version) is named in the run as <c>{resource}.{field}</c> and dropped, so the district can
/// tighten its profile.
/// </remarks>
public sealed class EdFiRoster(EdFiClient client, IClock clock, ITenantContext tenant)
{
    /// <summary>Fields every Ed-Fi resource carries that say nothing about anyone.</summary>
    private static readonly string[] Metadata = ["id", "_etag", "_lastModifiedDate", "link"];

    /// <summary>Relations that make a contact a student's guardian here, as the descriptor's code value.</summary>
    private static readonly string[] GuardianRelations = ["Mother", "Father", "Parent", "Guardian"];

    /// <summary>Where the guardians are in one data standard: contacts in DS5, parents in DS4.</summary>
    private sealed record GuardianResources(string Path, string Resource, string IdName, string AssociationPath, string AssociationResource, string ReferenceName);

    private static readonly GuardianResources Contacts =
        new("contacts", "contact", "contactUniqueId", "studentContactAssociations", "studentContactAssociation", "contactReference");

    private static readonly GuardianResources Parents =
        new("parents", "parent", "parentUniqueId", "studentParentAssociations", "studentParentAssociation", "parentReference");

    internal async Task<RosterRead> ReadAsync(
        DistrictConnectionRow row, OneRosterCredentials? credentials, HashSet<string> allowed, IReadOnlyList<SchoolEntry> ours, HashSet<string> dropped,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (credentials is null)
        {
            throw new EdFiException(EdFiErrors.Credentials);
        }

        string profile = row.ApiProfile ?? throw new EdFiException(EdFiErrors.Profile);
        bool grade = allowed.Contains("grade"), school = allowed.Contains("school"), birthday = allowed.Contains("date_of_birth"),
            status = allowed.Contains("enrollment_status");
        string token = await client.TokenAsync(credentials, ct).ConfigureAwait(false);
        Uri root = new(row.BaseUrl!);
        DateOnly today = clock.TodayIn(tenant.TimeZone);

        // Students.
        List<string> studentFields = ["studentUniqueId", "firstName", "lastSurname"];
        if (birthday)
        {
            studentFields.Add("birthDate");
        }

        List<(string Id, string? First, string? Last)> students = [];
        Dictionary<string, DateOnly> birthdays = new(StringComparer.Ordinal);
        await foreach (JsonElement record in client.ReadAsync(root, token, "students", "student", profile, ct).ConfigureAwait(false))
        {
            Drop("students", record, studentFields, dropped);
            if (Text(record, "studentUniqueId") is not { } id)
            {
                continue;
            }

            students.Add((id, Text(record, "firstName"), Text(record, "lastSurname")));
            if (birthday && Day(record, "birthDate") is { } dob)
            {
                birthdays[id] = dob;
            }
        }

        // Each student's current enrolment: the latest begun by today and, when its end can be read, not ended.
        Dictionary<string, (DateOnly Entry, string? School, short? Grade)> enrolled = new(StringComparer.Ordinal);
        if (grade || school || status)
        {
            List<string> fields = ["studentReference", "schoolReference", "entryDate"];
            if (grade)
            {
                fields.Add("entryGradeLevelDescriptor");
            }

            if (status)
            {
                fields.Add("exitWithdrawDate");
            }

            await foreach (JsonElement record in client.ReadAsync(root, token, "studentSchoolAssociations", "studentSchoolAssociation", profile, ct)
                               .ConfigureAwait(false))
            {
                Drop("studentSchoolAssociations", record, fields, dropped);
                if (Reference(record, "studentReference", "studentUniqueId") is not { } id || Day(record, "entryDate") is not { } entry || entry > today)
                {
                    continue;
                }

                if (status && Day(record, "exitWithdrawDate") is { } exit && exit <= today)
                {
                    continue;
                }

                if (!enrolled.TryGetValue(id, out var was) || entry > was.Entry)
                {
                    enrolled[id] = (entry, Reference(record, "schoolReference", "schoolId"),
                        grade ? GradeOf(Text(record, "entryGradeLevelDescriptor")) : null);
                }
            }
        }

        // Guardians: contacts (DS5), else parents (DS4).
        GuardianResources g = Contacts;
        Dictionary<string, List<string>> emails = new(StringComparer.Ordinal);
        try
        {
            await ReadGuardiansAsync(root, token, profile, g, emails, dropped, ct).ConfigureAwait(false);
        }
        catch (EdFiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            g = Parents;
            await ReadGuardiansAsync(root, token, profile, g, emails, dropped, ct).ConfigureAwait(false);
        }

        Dictionary<string, List<string>> guardiansOf = new(StringComparer.Ordinal);
        string[] associationFields = ["studentReference", g.ReferenceName, "relationDescriptor", "legalGuardian"];
        await foreach (JsonElement record in client.ReadAsync(root, token, g.AssociationPath, g.AssociationResource, profile, ct).ConfigureAwait(false))
        {
            Drop(g.AssociationPath, record, associationFields, dropped);
            if (Reference(record, "studentReference", "studentUniqueId") is { } student
                && Reference(record, g.ReferenceName, g.IdName) is { } guardian
                && IsGuardian(record))
            {
                (guardiansOf.TryGetValue(student, out List<string>? list) ? list : guardiansOf[student] = []).Add(guardian);
            }
        }

        // Schools, matched to the county's.
        Dictionary<string, Guid> schools = new(StringComparer.Ordinal);
        if (school)
        {
            await foreach (JsonElement record in client.ReadAsync(root, token, "schools", "school", profile, ct).ConfigureAwait(false))
            {
                if (Scalar(record, "schoolId") is { } id && RosterSync.SchoolFor(ours, Nces(record), Text(record, "nameOfInstitution")) is { } found)
                {
                    schools[id] = found;
                }
            }
        }

        // Each guardian address becomes an agent of its own, so the matching tries every one.
        Dictionary<string, string> agentEmails = new(StringComparer.Ordinal);
        List<RosterStudent> roster = [];
        foreach ((string id, string? first, string? last) in students)
        {
            List<string> agents = [];
            foreach (string guardian in guardiansOf.GetValueOrDefault(id) ?? [])
            {
                List<string> addresses = emails.GetValueOrDefault(guardian) ?? [];
                for (int i = 0; i < addresses.Count; i++)
                {
                    string agent = guardian + "#" + i.ToString(CultureInfo.InvariantCulture);
                    agentEmails[agent] = addresses[i];
                    agents.Add(agent);
                }
            }

            bool current = enrolled.TryGetValue(id, out var e);
            roster.Add(new RosterStudent(id, first, last, current ? e.Grade : null, current && school ? e.School : null, agents, !status || current));
        }

        return new RosterRead(roster, agentEmails, birthdays, schools);
    }

    private async Task ReadGuardiansAsync(
        Uri root, string token, string profile, GuardianResources g, Dictionary<string, List<string>> emails, HashSet<string> dropped, CancellationToken ct)
    {
        string[] fields = [g.IdName, "electronicMails"];
        await foreach (JsonElement record in client.ReadAsync(root, token, g.Path, g.Resource, profile, ct).ConfigureAwait(false))
        {
            Drop(g.Path, record, fields, dropped);
            if (Text(record, g.IdName) is not { } id
                || !record.TryGetProperty("electronicMails", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            List<string> addresses = [.. list.EnumerateArray().Select(m => Text(m, "electronicMailAddress")).Where(a => a is not null).Select(a => a!)];
            if (addresses.Count > 0)
            {
                emails[id] = addresses;
            }
        }
    }

    /// <summary>A legal guardian, or a mother, father, parent or guardian.</summary>
    private static bool IsGuardian(JsonElement record) =>
        (record.TryGetProperty("legalGuardian", out JsonElement legal) && legal.ValueKind == JsonValueKind.True)
        || (Code(Text(record, "relationDescriptor")) is { } relation && GuardianRelations.Contains(relation, StringComparer.OrdinalIgnoreCase));

    /// <summary>An entry grade descriptor as a grade here: pre-K -1, kindergarten 0, then 1 to 12.</summary>
    public static short? GradeOf(string? descriptor) => Code(descriptor) switch
    {
        "Preschool/Prekindergarten" => -1,
        "Kindergarten" => 0,
        "First grade" => 1,
        "Second grade" => 2,
        "Third grade" => 3,
        "Fourth grade" => 4,
        "Fifth grade" => 5,
        "Sixth grade" => 6,
        "Seventh grade" => 7,
        "Eighth grade" => 8,
        "Ninth grade" => 9,
        "Tenth grade" => 10,
        "Eleventh grade" => 11,
        "Twelfth grade" => 12,
        string other => RosterSync.Grade(other),
        null => null,
    };

    /// <summary>A descriptor's code value: what follows the <c>#</c> of <c>uri://ed-fi.org/GradeLevelDescriptor#Seventh grade</c>.</summary>
    private static string? Code(string? descriptor) =>
        descriptor is null ? null : descriptor[(descriptor.LastIndexOf('#') + 1)..].Trim() is { Length: > 0 } code ? code : null;

    /// <summary>The school's NCES id, among its identification codes.</summary>
    private static string? Nces(JsonElement record) =>
        record.TryGetProperty("educationOrganizationIdentificationCodes", out JsonElement codes) && codes.ValueKind == JsonValueKind.Array
            ? codes.EnumerateArray()
                .Where(c => string.Equals(Code(Text(c, "educationOrganizationIdentificationSystemDescriptor")), "NCES", StringComparison.OrdinalIgnoreCase))
                .Select(c => Text(c, "identificationCode"))
                .FirstOrDefault(c => c is not null)
            : null;

    /// <summary>Every field a record carried beyond <paramref name="kept"/> and the metadata, as <c>{resource}.{field}</c>.</summary>
    private static void Drop(string resource, JsonElement record, IReadOnlyCollection<string> kept, HashSet<string> dropped)
    {
        if (record.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty p in record.EnumerateObject())
        {
            if (!kept.Contains(p.Name, StringComparer.Ordinal) && !Metadata.Contains(p.Name, StringComparer.Ordinal) && p.Name.Length <= 64)
            {
                dropped.Add(resource + "." + p.Name);
            }
        }
    }

    private static string? Text(JsonElement record, string name) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text ? text.Trim() : null;

    /// <summary>A key that may be a string or a number (a school's id is a number).</summary>
    private static string? Scalar(JsonElement record, string name) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out JsonElement value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() is { Length: > 0 } s ? s.Trim() : null,
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static string? Reference(JsonElement record, string reference, string key) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(reference, out JsonElement r) ? Scalar(r, key) : null;

    private static DateOnly? Day(JsonElement record, string name) =>
        Text(record, name) is { } text && DateOnly.TryParseExact(text.Length > 10 ? text[..10] : text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out DateOnly day)
            ? day
            : null;
}

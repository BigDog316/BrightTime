using System.Globalization;
using System.Text.Json;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BrightTime.Modules.Integrations.OneRoster;

/// <summary>One sync of a connection, as its organisers see it.</summary>
public sealed record RosterRunView(
    Guid Id,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string State,
    Guid? RequestedBy,
    int Read,
    int Matched,
    int Unmatched,
    int Ambiguous,
    int Inactive,
    int Applied,
    string[] FieldsDropped,
    string? Error);

/// <summary>A student as the district sent them, reduced to what the agreement allows.</summary>
internal sealed record RosterStudent(string SourcedId, string? GivenName, string? FamilyName, short? Grade, string? SchoolRef, IReadOnlyList<string> AgentIds, bool Active);

/// <summary>
/// What one source read (D160, D166): the students; the guardians' addresses by the ids students
/// name them by; days of birth, when allowed; and the district's schools found among the county's.
/// </summary>
internal sealed record RosterRead(
    List<RosterStudent> Students,
    Dictionary<string, string> AgentEmails,
    Dictionary<string, DateOnly> Birthdays,
    Dictionary<string, Guid> Schools);

/// <summary>
/// The roster sync: OneRoster's API (D160), Ed-Fi's (D166) and OneRoster files over SFTP (D170). Reads a district's students, a page at a time and only the fields the
/// connection's agreement names, and finds each among the households families made: through the
/// guardians the district names, whose confirmed email addresses are an account here, and the
/// young person's name (and day of birth, when allowed). A match fills in the young person's grade
/// and school, when those fields are allowed, and is remembered under a keyed hash of the district's
/// id for the student. Nothing else the district sends is kept: not names, not addresses, not days
/// of birth; fields it sends unasked are named in the run and dropped.
/// </summary>
/// <remarks>
/// <para>
/// No household, member or account is ever made from a roster: a child's record here is one their
/// family made. A guardian's phone isn't used: account phone numbers aren't indexed, and a
/// household's contact numbers aren't confirmed, so anyone could type in someone else's.
/// </para>
/// <para>
/// A run is recorded in <c>roster_sync_run</c> with how each student came out, and audited. When
/// the district can't be reached or refuses, the run fails with a code, never the district's own
/// words, and nothing is changed.
/// </para>
/// </remarks>
public sealed partial class RosterSync(
    IntegrationsDbContext db,
    ITenantContext tenant,
    IClock clock,
    IKeyVault vault,
    OneRosterClient client,
    EdFi.EdFiRoster edfi,
    OneRosterFiles files,
    HmacTokenHasher hasher,
    IIdentityQueries identity,
    IRosterMatching matching,
    IGeographyQueries geography,
    IFeatureFlags flags,
    DistrictConnections connections,
    AuditTrail audit,
    ILogger<RosterSync> logger)
{
    public const string Finished = "integration.roster_sync.finished";

    /// <summary>The run broke on our side, not the district's.</summary>
    public const string Internal = "sync.internal";

    /// <summary>The connection was switched off while the run was reading.</summary>
    public const string SwitchedOff = "sync.switched_off";

    /// <summary>The keyed hash's purpose: a district's id for a student, under one connection.</summary>
    public const string HashPurpose = "roster.student";

    public const int MatchBatch = 500;

    /// <summary>A run still marked running after this long is presumed dead, and another may start.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);

    private static readonly string[] GuardianRoles = ["parent", "guardian"];

    /// <summary>
    /// Syncs <paramref name="connectionId"/> if the county's switch and the connection are on and
    /// nothing is missing; returns the run, or null when there was nothing to run.
    /// </summary>
    public async Task<RosterRunView?> RunAsync(Guid connectionId, Guid? requestedBy, CancellationToken cancellationToken = default)
    {
        if (!await flags.IsEnabledAsync(FeatureFlagKeys.DistrictConnections, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Guid runId = UuidV7.NewId();
        DateTimeOffset now = clock.StoredNow();
        DateTimeOffset stale = now - StaleAfter;
        Guid tenantId = tenant.TenantId.Value;
        DistrictConnectionRow? row = await db.InTransactionAsync(async ct =>
        {
            DistrictConnectionRow? found = await connections.RowForSyncAsync(connectionId, ct).ConfigureAwait(false);
            if (found is null || !found.IsEnabled || DistrictConnections.SyncNeeds(found).Count > 0)
            {
                return null;
            }

            bool running = await db.Database.SqlQuery<int>(
                    $"select 1 as \"Value\" from integration.roster_sync_run where connection_id = {connectionId} and state = 'running' and started_at > {stale}")
                .AnyAsync(ct).ConfigureAwait(false);
            if (running)
            {
                return null;
            }

            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into integration.roster_sync_run (id, tenant_id, connection_id, started_at, state, requested_by)
                 values ({runId}, {tenantId}, {connectionId}, {now}, 'running', {requestedBy})
                 """, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"update integration.district_connection set last_sync_state = 'running' where id = {connectionId}", ct).ConfigureAwait(false);
            return found;
        }, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        Tally tally = new();
        string? error = null;
        try
        {
            await SyncAsync(row, tally, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OneRosterException or EdFi.EdFiException or RosterFileException)
        {
            error = ex.Message;
            LogFailed(logger, connectionId, error);
        }
#pragma warning disable CA1031 // The run is closed as failed rather than left running; the exception is logged by type only, since it may carry what the district sent.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            error = Internal;
            LogBroke(logger, connectionId, ex.GetType().Name);
        }

        string state = error is null ? "succeeded" : "failed";
        DateTimeOffset done = clock.StoredNow();
        string[] dropped = [.. tally.Dropped.Order(StringComparer.Ordinal)];
        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 update integration.roster_sync_run
                    set completed_at = {done}, state = {state}, error = {error}, records_read = {tally.Read},
                        records_matched = {tally.Matched}, records_unmatched = {tally.Unmatched}, records_ambiguous = {tally.Ambiguous},
                        records_inactive = {tally.Inactive}, records_applied = {tally.Applied},
                        records_rejected = {tally.Unmatched + tally.Ambiguous}, fields_dropped = {dropped}
                  where id = {runId}
                 """, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"update integration.district_connection set last_sync_at = {done}, last_sync_state = {state} where id = {connectionId}", ct).ConfigureAwait(false);
            await audit.RecordInTransactionAsync(db, new AuditAccess
            {
                Action = Finished,
                ActorId = requestedBy is { } by ? new UserId(by) : null,
                SubjectKind = "district_connection",
                SubjectIds = [connectionId],
                Detail = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["run"] = runId.ToString("D", CultureInfo.InvariantCulture),
                    ["state"] = state,
                    ["read"] = tally.Read.ToString(CultureInfo.InvariantCulture),
                    ["matched"] = tally.Matched.ToString(CultureInfo.InvariantCulture),
                    ["applied"] = tally.Applied.ToString(CultureInfo.InvariantCulture),
                },
            }, ct).ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<RosterRunView> runs = await connections.RunsAsync(connectionId, 1, cancellationToken).ConfigureAwait(false);
        return runs.Count > 0 ? runs[0] : null;
    }

    private sealed class Tally
    {
        public int Read { get; set; }

        public int Matched { get; set; }

        public int Unmatched { get; set; }

        public int Ambiguous { get; set; }

        public int Inactive { get; set; }

        public int Applied { get; set; }

        public HashSet<string> Dropped { get; } = new(StringComparer.Ordinal);
    }

    private async Task SyncAsync(DistrictConnectionRow row, Tally tally, CancellationToken ct)
    {
        HashSet<string> allowed = new(row.DataElements, StringComparer.Ordinal);
        IReadOnlyList<SchoolEntry> ours = allowed.Contains("school")
            ? [.. (await geography.GetSchoolsAsync(ct).ConfigureAwait(false)).Where(s => row.DistrictId is null || s.DistrictId == row.DistrictId)]
            : [];
        string? secret = await SecretAsync(row, ct).ConfigureAwait(false);
        RosterRead read = row.Provider switch
        {
            DistrictProviders.EdFi =>
                await edfi.ReadAsync(row, secret is null ? null : OneRosterCredentials.TryParse(secret), allowed, ours, tally.Dropped, ct).ConfigureAwait(false),
            DistrictProviders.CsvSftp =>
                await files.ReadAsync(row, secret is null ? null : SftpCredentials.TryParse(secret), allowed, ours, tally.Dropped, ct).ConfigureAwait(false),
            _ => await ReadOneRosterAsync(row, secret is null ? null : OneRosterCredentials.Parse(secret), allowed, ours, tally.Dropped, ct).ConfigureAwait(false),
        };
        await MatchAsync(row, read, tally, ct).ConfigureAwait(false);
    }

    /// <summary>The connection's credentials from the vault, or null when they aren't there.</summary>
    private async Task<string?> SecretAsync(DistrictConnectionRow row, CancellationToken ct)
    {
        try
        {
            return await vault.GetSecretAsync(row.CredentialRef!, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<RosterRead> ReadOneRosterAsync(
        DistrictConnectionRow row, OneRosterCredentials? credentials, HashSet<string> allowed, IReadOnlyList<SchoolEntry> ours, HashSet<string> dropped,
        CancellationToken ct)
    {
        if (credentials is null)
        {
            throw new OneRosterException(OneRosterErrors.Credentials);
        }

        bool grade = allowed.Contains("grade"), school = allowed.Contains("school"), birthday = allowed.Contains("date_of_birth"),
            status = allowed.Contains("enrollment_status");
        string token = await client.TokenAsync(credentials, birthday, ct).ConfigureAwait(false);
        Uri root = new(row.BaseUrl!);

        // Students: only what the agreement allows, and the guardians they name.
        List<string> fields = ["sourcedId", "givenName", "familyName", "agents"];
        if (grade)
        {
            fields.Add("grades");
        }

        if (school)
        {
            fields.AddRange(["primaryOrg", "roles"]);
        }

        if (status)
        {
            fields.AddRange(["status", "enabledUser"]);
        }

        List<RosterStudent> students = [];
        await foreach (JsonElement record in client.ReadAsync(root, token, "students", fields, ct).ConfigureAwait(false))
        {
            Drop(record, fields, dropped);
            if (Text(record, "sourcedId") is not { } id)
            {
                continue;
            }

            students.Add(new RosterStudent(
                id, Text(record, "givenName"), Text(record, "familyName"), grade ? GradeOf(record) : null, school ? SchoolRefOf(record) : null,
                Refs(record, "agents"), !status || IsActive(record)));
        }

        // Guardians: the users the students name as agents, with a guardian's role and an address.
        HashSet<string> agentIds = new(students.SelectMany(s => s.AgentIds), StringComparer.Ordinal);
        Dictionary<string, string> agentEmails = new(StringComparer.Ordinal);
        string[] userFields = ["sourcedId", "email", "roles"];
        await foreach (JsonElement record in client.ReadAsync(root, token, "users", userFields, ct).ConfigureAwait(false))
        {
            Drop(record, userFields, dropped);
            if (Text(record, "sourcedId") is { } id && agentIds.Contains(id) && Text(record, "email") is { } email && HasGuardianRole(record))
            {
                agentEmails[id] = email;
            }
        }

        Dictionary<string, DateOnly> birthdays = new(StringComparer.Ordinal);
        if (birthday)
        {
            HashSet<string> studentIds = new(students.Select(s => s.SourcedId), StringComparer.Ordinal);
            string[] demographicFields = ["sourcedId", "birthDate"];
            await foreach (JsonElement record in client.ReadAsync(root, token, "demographics", demographicFields, ct).ConfigureAwait(false))
            {
                Drop(record, demographicFields, dropped);
                if (Text(record, "sourcedId") is { } id && studentIds.Contains(id)
                    && DateOnly.TryParseExact(Text(record, "birthDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
                {
                    birthdays[id] = day;
                }
            }
        }

        Dictionary<string, Guid> schools = new(StringComparer.Ordinal);
        if (school)
        {
            string[] schoolFields = ["sourcedId", "name", "identifier"];
            await foreach (JsonElement record in client.ReadAsync(root, token, "schools", schoolFields, ct).ConfigureAwait(false))
            {
                Drop(record, schoolFields, dropped);
                if (Text(record, "sourcedId") is { } id && SchoolFor(ours, Text(record, "identifier"), Text(record, "name")) is { } ours1)
                {
                    schools[id] = ours1;
                }
            }
        }

        return new RosterRead(students, agentEmails, birthdays, schools);
    }

    /// <summary>Finds the students read among the families here, fills in what's allowed, and remembers each match.</summary>
    private async Task MatchAsync(DistrictConnectionRow row, RosterRead read, Tally tally, CancellationToken ct)
    {
        (List<RosterStudent> students, Dictionary<string, string> agentEmails, Dictionary<string, DateOnly> birthdays, Dictionary<string, Guid> schools) =
            (read.Students, read.AgentEmails, read.Birthdays, read.Schools);
        bool grade = row.DataElements.Contains("grade", StringComparer.Ordinal), school = row.DataElements.Contains("school", StringComparer.Ordinal);
        tally.Read = students.Count;
        IReadOnlyDictionary<string, Guid> accounts = await identity.FindAdultsByConfirmedEmailAsync([.. agentEmails.Values.Distinct(StringComparer.OrdinalIgnoreCase)], ct).ConfigureAwait(false);
        Dictionary<string, Guid> known = await KnownAsync(row.Id, ct).ConfigureAwait(false);

        foreach (RosterStudent[] batch in students.Where(s => s.Active).Chunk(MatchBatch))
        {
            // Switched off part-way, it stops: a purge may already be taking back what it filled in (D161).
            if (!await connections.StillOnAsync(row.Id, ct).ConfigureAwait(false))
            {
                throw new OneRosterException(SwitchedOff);
            }

            List<RosterCandidate> candidates = [];
            Dictionary<string, (RosterStudent Student, string Hash)> byKey = new(StringComparer.Ordinal);
            foreach (RosterStudent s in batch)
            {
                string hash = Convert.ToHexString(await hasher.HashAsync(tenant.TenantId, HashPurpose, row.Id.ToString("N") + "\n" + s.SourcedId, ct).ConfigureAwait(false));
                byKey[hash] = (s, hash);
                Guid[] guardians = [.. s.AgentIds.Select(a => agentEmails.GetValueOrDefault(a)).Where(e => e is not null)
                    .Select(e => accounts.TryGetValue(e!, out Guid user) ? user : Guid.Empty).Where(g => g != Guid.Empty).Distinct()];
                candidates.Add(new RosterCandidate(hash, known.TryGetValue(hash, out Guid member) ? member : null,
                    s.GivenName ?? "", s.FamilyName ?? "", birthdays.TryGetValue(s.SourcedId, out DateOnly dob) ? dob : null, guardians));
            }

            IReadOnlyList<RosterMatch> matches = await matching.MatchAsync(candidates, ct).ConfigureAwait(false);
            List<RosterFacts> facts = [];
            List<(string Hash, Guid Member)> seen = [];
            foreach (RosterMatch m in matches)
            {
                switch (m.Outcome)
                {
                    case RosterOutcomes.Matched:
                        tally.Matched++;
                        RosterStudent s = byKey[m.Key].Student;
                        seen.Add((m.Key, m.MemberId!.Value));
                        facts.Add(new RosterFacts(m.MemberId.Value, s.Grade,
                            s.SchoolRef is { } r && schools.TryGetValue(r, out Guid sid) ? sid : null, grade, school));
                        break;
                    case RosterOutcomes.Ambiguous:
                        tally.Ambiguous++;
                        break;
                    default:
                        tally.Unmatched++;
                        break;
                }
            }

            tally.Applied += (await matching.ApplyAsync(facts, row.Id, ct).ConfigureAwait(false)).Count;
            await RememberAsync(row.Id, seen, ct).ConfigureAwait(false);
        }

        tally.Inactive = students.Count(s => !s.Active);
    }

    private Task<Dictionary<string, Guid>> KnownAsync(Guid connectionId, CancellationToken cancellationToken) =>
        db.InTransactionAsync(async ct => (await db.Database.SqlQuery<KnownStudent>(
                    $"""
                     select external_id_hash as "Hash", internal_id as "MemberId" from integration.external_identity_map
                      where connection_id = {connectionId} and entity_kind = 'student'
                     """)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(k => Convert.ToHexString(k.Hash), k => k.MemberId, StringComparer.Ordinal), cancellationToken);

    private sealed record KnownStudent(byte[] Hash, Guid MemberId);

    private Task RememberAsync(Guid connectionId, List<(string Hash, Guid Member)> seen, CancellationToken cancellationToken)
    {
        if (seen.Count == 0)
        {
            return Task.CompletedTask;
        }

        Guid tenantId = tenant.TenantId.Value;
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync(async ct =>
        {
            foreach ((string hex, Guid member) in seen)
            {
                Guid id = UuidV7.NewId();
                byte[] hash = Convert.FromHexString(hex);
                await db.Database.ExecuteSqlAsync(
                    $"""
                     insert into integration.external_identity_map (id, tenant_id, connection_id, entity_kind, external_id_hash, internal_id, first_seen_at, last_seen_at)
                     values ({id}, {tenantId}, {connectionId}, 'student', {hash}, {member}, {now}, {now})
                     on conflict (connection_id, entity_kind, external_id_hash)
                     do update set internal_id = excluded.internal_id, last_seen_at = excluded.last_seen_at
                     """, ct).ConfigureAwait(false);
            }

            return 0;
        }, cancellationToken);
    }

    /// <summary>Books a sync for now, as asked; one already waiting absorbs it.</summary>
    public static Task<bool> BookNowAsync(BrightTimeDbContext db, TenantId tenant, Guid connectionId, Guid requestedBy, CancellationToken ct) =>
        db.EnqueueJobAsync(new JobRequest
        {
            JobType = RosterSyncHandler.JobType,
            TenantId = tenant,
            UniqueKey = RosterSyncHandler.KeyFor(connectionId, nightly: false),
            Payload = new RosterSyncHandler.Request(connectionId, false, requestedBy),
        }, ct);

    /// <summary>Books the connection's nightly sync; one already waiting absorbs it.</summary>
    public static Task<bool> BookNightlyAsync(BrightTimeDbContext db, TenantId tenant, Guid connectionId, DateTimeOffset runAfter, CancellationToken ct) =>
        db.EnqueueJobAsync(new JobRequest
        {
            JobType = RosterSyncHandler.JobType,
            TenantId = tenant,
            UniqueKey = RosterSyncHandler.KeyFor(connectionId, nightly: true),
            Payload = new RosterSyncHandler.Request(connectionId, true, null),
            RunAfter = runAfter,
        }, ct);

    /// <summary>Every field a record carried that wasn't asked for, by name.</summary>
    private static void Drop(JsonElement record, IReadOnlyCollection<string> asked, HashSet<string> dropped)
    {
        if (record.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty p in record.EnumerateObject())
        {
            if (!asked.Contains(p.Name, StringComparer.Ordinal) && p.Name.Length <= 64)
            {
                dropped.Add(p.Name);
            }
        }
    }

    private static string? Text(JsonElement record, string name) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { Length: > 0 } text ? text.Trim() : null;

    private static string[] Refs(JsonElement record, string name) =>
        record.TryGetProperty(name, out JsonElement list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(r => Text(r, "sourcedId")).Where(id => id is not null).Select(id => id!)]
            : [];

    /// <summary>The first of a student's grades that is a school grade here: pre-K -1, kindergarten 0, then 1 to 12 (CEDS codes).</summary>
    public static short? GradeOf(JsonElement record)
    {
        if (!record.TryGetProperty("grades", out JsonElement grades) || grades.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement g in grades.EnumerateArray())
        {
            if (g.ValueKind == JsonValueKind.String && Grade(g.GetString()) is { } grade)
            {
                return grade;
            }
        }

        return null;
    }

    public static short? Grade(string? code) => code?.Trim().ToUpperInvariant() switch
    {
        "PK" => -1,
        "KG" => 0,
        { Length: 2 } two when short.TryParse(two, NumberStyles.None, CultureInfo.InvariantCulture, out short n) && n is >= 1 and <= 12 => n,
        _ => null,
    };

    /// <summary>The student's school: their primary organisation, else the organisation of their primary role.</summary>
    private static string? SchoolRefOf(JsonElement record)
    {
        if (record.TryGetProperty("primaryOrg", out JsonElement primary) && Text(primary, "sourcedId") is { } org)
        {
            return org;
        }

        if (record.TryGetProperty("roles", out JsonElement roles) && roles.ValueKind == JsonValueKind.Array)
        {
            JsonElement[] all = [.. roles.EnumerateArray()];
            JsonElement? chosen = all.FirstOrDefault(r => Text(r, "roleType") == "primary") is { ValueKind: JsonValueKind.Object } p ? p
                : all.Length > 0 ? all[0] : null;
            if (chosen is { } role && role.TryGetProperty("org", out JsonElement o))
            {
                return Text(o, "sourcedId");
            }
        }

        return null;
    }

    private static bool IsActive(JsonElement record)
    {
        if (Text(record, "status") is { } s && !string.Equals(s, "active", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // A boolean in 1.2, a string in 1.1.
        return !record.TryGetProperty("enabledUser", out JsonElement enabled)
               || enabled.ValueKind == JsonValueKind.True
               || (enabled.ValueKind == JsonValueKind.String && string.Equals(enabled.GetString(), "true", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasGuardianRole(JsonElement record)
    {
        if (!record.TryGetProperty("roles", out JsonElement roles) || roles.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        return roles.EnumerateArray().Any(r => Text(r, "role") is { } role && GuardianRoles.Contains(role, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The county's school for a district's: by NCES id, else by name.</summary>
    internal static Guid? SchoolFor(IReadOnlyList<SchoolEntry> ours, string? identifier, string? name)
    {
        if (identifier is not null && ours.FirstOrDefault(s => s.NcesSchoolId == identifier) is { } byId)
        {
            return byId.Id;
        }

        return name is not null && ours.Where(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)).ToList() is [var one] ? one.Id : null;
    }

    [LoggerMessage(EventId = 5301, Level = LogLevel.Warning, Message = "The roster sync of district connection {Connection} stopped: {Code}.")]
    private static partial void LogFailed(ILogger logger, Guid connection, string code);

    [LoggerMessage(EventId = 5302, Level = LogLevel.Error, Message = "The roster sync of district connection {Connection} broke: {Exception}.")]
    private static partial void LogBroke(ILogger logger, Guid connection, string exception);
}

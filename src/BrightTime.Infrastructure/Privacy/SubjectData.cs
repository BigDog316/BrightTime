using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Persistence;
using BrightTime.SharedKernel.Ids;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BrightTime.Infrastructure.Privacy;

/// <summary>
/// One module's part of a person's copy of their data (D163): a JSON object of named lists of
/// records, written as <c>{Name}.json</c>, and any files that go with it.
/// </summary>
public sealed record SubjectSection(string Name, JsonObject Records)
{
    public IReadOnlyList<SubjectFile> Files { get; init; } = [];

    /// <summary>Anything the reader should know that the records can't say (what was left out, and why).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>A file in the copy, at a path relative to its root.</summary>
public sealed record SubjectFile(string Path, byte[] Bytes);

/// <summary>
/// What a module keeps about one person, for that person's copy of their data (D163).
/// </summary>
/// <remarks>
/// <para>
/// Every module that keeps records about people registers one. <see cref="Covers"/> and
/// <see cref="LeftOut"/> together name every column of the module's that points at an account
/// (<c>schema.table.column</c>): either the copy reads the person's records by it, or it's left
/// out, with the reason. <c>SubjectCoverageTests</c> holds the union of every module's to the
/// database's own list, so a new table that names a person fails the build until it's decided.
/// </para>
/// <para>
/// Records come from <see cref="SubjectRows"/>, which takes out secrets, internal keys and other
/// people's account ids, whatever the query selected.
/// </para>
/// </remarks>
public interface ISubjectData
{
    /// <summary>The section's name and file: <c>identity</c>, <c>learning</c>, ...</summary>
    string Name { get; }

    /// <summary>The columns the copy reads a person's records by.</summary>
    IReadOnlyCollection<string> Covers { get; }

    /// <summary>The columns that name a person but whose rows aren't in their copy, each with why.</summary>
    IReadOnlyDictionary<string, string> LeftOut { get; }

    /// <summary>Everything this module keeps about <paramref name="person"/>, as of now.</summary>
    Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default);
}

/// <summary>Why a column's rows aren't in the person's copy, in the words the coverage lists use.</summary>
public static class LeftOutBecause
{
    public const string StaffWork = "Records of work done for an organisation or the county, not about the person who did it.";
    public const string Secret = "Sign-in secrets: copying them out would weaken the account.";
    public const string Anonymous = "Never linked to the person: it's anonymous or pseudonymous by design.";
    public const string Safety = "Telling someone about this could put a young person at risk.";
    public const string Bookkeeping = "The platform's own bookkeeping about delivering or processing; what it carried is in the copy elsewhere.";
}

/// <summary>What a subject query is given: the person, and any ids a module has already found.</summary>
public sealed record SubjectParameters(Guid Person)
{
    /// <summary>Bound as <c>@ids</c> (uuid[]).</summary>
    public IReadOnlyCollection<Guid> Ids { get; init; } = [];

    /// <summary>The <c>*_enc</c> columns to decrypt into the record, under the name without <c>_enc</c>; any other is left out.</summary>
    public IReadOnlyCollection<string> Decrypt { get; init; } = [];
}

/// <summary>
/// Reads a person's rows as JSON records for their copy (D163). Each query selects one
/// <c>jsonb</c> per row, usually <c>to_jsonb(t)</c>, with <c>@person</c> (and <c>@ids</c>) bound.
/// </summary>
/// <remarks>
/// Whatever the query selected, a record leaves without:
/// <list type="bullet">
///   <item><c>tenant_id</c>;</item>
///   <item>hashes, blind indexes, key ids, salts, security and concurrency stamps, normalised
///   copies, screening results, idempotency keys;</item>
///   <item>any account id: names ending <c>user_id</c> or <c>_by</c>, so other people's ids never
///   reach the copy (the person's own is implied);</item>
///   <item>encrypted columns, unless decrypted on purpose (<see cref="SubjectParameters.Decrypt"/>);</item>
///   <item>any other binary value (<c>bytea</c> comes out of <c>to_jsonb</c> as <c>\x…</c>).</item>
/// </list>
/// </remarks>
public sealed class SubjectRows(BrightTimeDbContext db, IFieldCipher cipher, TenantId tenant)
{
    private static readonly string[] DroppedSuffixes = ["_hash", "_blind_index", "_key_id", "_salt", "user_id", "_by"];

    private static readonly HashSet<string> DroppedNames = new(StringComparer.Ordinal)
    {
        "tenant_id", "security_stamp", "concurrency_stamp", "screen_result", "idempotency_key", "client_record_id",
    };

    /// <summary>The rows <paramref name="sql"/> selects, cleaned.</summary>
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Each module passes a constant query; the person and ids are bound parameters.")]
    public Task<JsonArray> ReadAsync(string sql, SubjectParameters parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return db.InTransactionAsync(async ct =>
        {
            List<string> raw = [];
            System.Data.Common.DbConnection connection = db.Database.GetDbConnection();
            await using (System.Data.Common.DbCommand command = connection.CreateCommand())
            {
                command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = sql;
                command.Parameters.Add(new NpgsqlParameter("person", parameters.Person));
                command.Parameters.Add(new NpgsqlParameter("ids", parameters.Ids.ToArray()));
                await using System.Data.Common.DbDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    raw.Add(await reader.GetFieldValueAsync<string>(0, ct).ConfigureAwait(false));
                }
            }

            JsonArray rows = [];
            foreach (string json in raw)
            {
                rows.Add(await CleanAsync(JsonNode.Parse(json)!.AsObject(), parameters.Decrypt, ct).ConfigureAwait(false));
            }

            return rows;
        }, cancellationToken);
    }

    /// <summary>Whether the copy keeps a field by this name (the decryption apart).</summary>
    public static bool Keeps(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return !DroppedNames.Contains(name)
            && !name.StartsWith("normalized_", StringComparison.Ordinal)
            && !name.EndsWith("_enc", StringComparison.Ordinal)
            && !DroppedSuffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal));
    }

    private async Task<JsonObject> CleanAsync(JsonObject row, IReadOnlyCollection<string> decrypt, CancellationToken ct)
    {
        JsonObject clean = [];
        foreach ((string name, JsonNode? value) in row.ToList())
        {
            string? text = value is JsonValue v && v.TryGetValue(out string? s) ? s : null;
            if (name.EndsWith("_enc", StringComparison.Ordinal) && decrypt.Contains(name))
            {
                clean[name[..^4]] = text is { Length: > 2 } && text.StartsWith("\\x", StringComparison.Ordinal)
                    ? await cipher.DecryptAsync(tenant, Convert.FromHexString(text.AsSpan(2)), ct).ConfigureAwait(false)
                    : null;
                continue;
            }

            if (!Keeps(name) || (text is not null && text.StartsWith("\\x", StringComparison.Ordinal)))
            {
                continue;
            }

            row.Remove(name);
            clean[name] = value;
        }

        return clean;
    }
}

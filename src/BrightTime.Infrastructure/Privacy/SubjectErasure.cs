using System.Diagnostics.CodeAnalysis;
using BrightTime.Infrastructure.Persistence;
using BrightTime.SharedKernel.Ids;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BrightTime.Infrastructure.Privacy;

/// <summary>
/// What a module does with one person's records when their account is deleted (D164).
/// </summary>
/// <remarks>
/// <para>
/// The account itself stays, emptied, so that whatever others rely on can still point at it
/// (Identity clears it last). Every module that keeps records about people registers one, and
/// <see cref="Columns"/> says, for every column of the module's that points at an account
/// (<c>schema.table.column</c>), what erasing does with its rows: one of <see cref="Erased"/>'s
/// phrases. <c>SubjectRequestApiTests</c> holds the union of every module's to the database's
/// own list, as it does for the copy (<see cref="ISubjectData"/>).
/// </para>
/// <para>
/// Each erasure runs in the module's own transaction and may run again after a failure, so it
/// must leave the same result run twice.
/// </para>
/// </remarks>
public interface ISubjectErasure
{
    /// <summary>The module, for the log.</summary>
    string Name { get; }

    /// <summary>Every column of the module's that names a person, and what erasing does with its rows.</summary>
    IReadOnlyDictionary<string, string> Columns { get; }

    /// <summary>
    /// What, in this module, the deletion must wait for (<see cref="ErasureHolds"/>): nothing, as a
    /// rule. Asked when the deletion is asked for, and again before it's carried out.
    /// </summary>
    Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default);

    /// <summary>Erases the person's records in this module; returns how many rows it changed or deleted.</summary>
    Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default);
}

/// <summary>What erasing does with a column's rows, in the words the coverage lists use.</summary>
public static class Erased
{
    public const string Deleted = "Deleted with the person.";
    public const string Unlinked = "Kept, no longer linked to the person.";
    public const string Cleared = "Kept for others who rely on it, with what identified the person cleared.";
    public const string StaffWork = "Kept: work done for an organisation or the county, pointing at the emptied account.";
    public const string Record = "Kept for others who rely on it (funders, the organisation, the other person), pointing at the emptied account.";
    public const string Holds = "The deletion waits while any is in force.";
}

/// <summary>
/// Why a deletion waits (D164), as the request's <c>held_for</c> says. <see cref="Safety"/> is all
/// the person is told about a report, a mute or suspension, or a restricted contact: saying which
/// could put a young person at risk.
/// </summary>
public static class ErasureHolds
{
    public const string Safety = "safety";
    public const string Household = "household";
    public const string ChildProfiles = "child_profiles";
    public const string Organisation = "organisation";

    public static IReadOnlyList<string> All { get; } = [Safety, Household, ChildProfiles, Organisation];
}

/// <summary>Runs a module's erasure statements in one transaction, under the tenant's RLS, with <c>@person</c> bound.</summary>
public static class ErasureSql
{
    /// <summary>Runs each statement in turn; returns the rows they changed between them.</summary>
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Each module passes constant statements; the person is a bound parameter.")]
    public static Task<int> RunAsync(BrightTimeDbContext db, UserId person, IEnumerable<string> statements, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        List<string> all = [.. statements];
        return db.InTransactionAsync(async ct =>
        {
            int changed = 0;
            foreach (string sql in all)
            {
                changed += await db.Database.ExecuteSqlRawAsync(sql, [new NpgsqlParameter("person", person.Value)], ct).ConfigureAwait(false);
            }

            return changed;
        }, cancellationToken);
    }

    /// <summary>Whether <paramref name="sql"/> (one boolean named <c>Value</c>, <c>@person</c> bound) is true.</summary>
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Each module passes a constant query; the person is a bound parameter.")]
    public static Task<bool> AnyAsync(BrightTimeDbContext db, UserId person, string sql, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.InTransactionAsync(ct => db.Database.SqlQueryRaw<bool>(sql, new NpgsqlParameter("person", person.Value)).SingleAsync(ct), cancellationToken);
    }

    /// <summary>The ids <paramref name="sql"/> selects (one uuid column named <c>Value</c>), <c>@person</c> bound.</summary>
    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Each module passes a constant query; the person is a bound parameter.")]
    public static Task<List<Guid>> IdsAsync(BrightTimeDbContext db, UserId person, string sql, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.InTransactionAsync(ct => db.Database.SqlQueryRaw<Guid>(sql, new NpgsqlParameter("person", person.Value)).ToListAsync(ct), cancellationToken);
    }
}

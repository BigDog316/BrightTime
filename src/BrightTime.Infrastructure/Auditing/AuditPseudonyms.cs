using BrightTime.Infrastructure.Persistence;
using BrightTime.SharedKernel.Ids;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Infrastructure.Auditing;

/// <summary>
/// An erased person in the audit log (Q5, D164): every entry of the tenant's that names them keeps
/// its place, with their id replaced by one new random id that's kept nowhere, through
/// <c>platform.pseudonymise_audit()</c>, which only the worker may call.
/// </summary>
public static class AuditPseudonyms
{
    /// <summary>Replaces <paramref name="person"/>'s id in the current tenant's audit; returns the entries changed.</summary>
    public static Task<long> PseudonymiseAsync(BrightTimeDbContext db, UserId person, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        Guid p = person.Value;
        return db.InTransactionAsync(
            ct => db.Database.SqlQuery<long>($"""select platform.pseudonymise_audit({p}) as "Value" """).SingleAsync(ct),
            cancellationToken);
    }
}

using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Directory.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Directory.Privacy;

/// <summary>
/// A person's places in organisations, deleted with them (D164): their memberships and the
/// clearances recorded for them. It waits while they're the last admin of an organisation that's
/// still going, so it isn't left with nobody to run it.
/// </summary>
public sealed class DirectorySubjectErasure(DirectoryDbContext db) : ISubjectErasure
{
    public string Name => "organisations";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["directory.org_membership.user_id"] = Erased.Deleted,
        ["directory.staff_clearance.user_id"] = Erased.Deleted,
        ["directory.org_membership.invited_by"] = Erased.StaffWork,
        ["directory.organisation.primary_contact_user_id"] = Erased.StaffWork,
        ["directory.organisation.reviewed_by"] = Erased.StaffWork,
        ["directory.organisation_document.verified_by"] = Erased.StaffWork,
        ["directory.organisation_vetting_event.actor_id"] = Erased.StaffWork,
        ["directory.staff_clearance.recorded_by"] = Erased.StaffWork,
    };

    public async Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        await ErasureSql.AnyAsync(db, person,
            """
            select exists (
              select 1 from directory.org_membership m
                join directory.organisation o on o.id = m.org_id and o.status not in ('withdrawn','rejected')
               where m.user_id = @person and m.status = 'active' and m.org_role in ('owner','admin')
                 and not exists (select 1 from directory.org_membership other
                                  where other.org_id = m.org_id and other.user_id <> @person
                                    and other.status = 'active' and other.org_role in ('owner','admin'))) as "Value"
            """, cancellationToken).ConfigureAwait(false)
            ? [ErasureHolds.Organisation]
            : [];

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) =>
        ErasureSql.RunAsync(db, person,
        [
            "delete from directory.org_membership where user_id = @person",
            "delete from directory.staff_clearance where user_id = @person",
        ], cancellationToken);
}

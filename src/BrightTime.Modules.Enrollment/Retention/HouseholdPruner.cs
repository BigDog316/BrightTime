using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.SharedKernel.Ids;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Enrollment.Retention;

/// <summary>
/// Households nobody has used for the tenant's <c>household</c> period (D186): no application
/// started, sent, decided, withdrawn or changed, and no enrolment begun or ended, since; none
/// still open or active. Attendance only happens while an enrolment runs, so it's covered.
/// Identity then passes over any whose accounts were signed in to since, and books a deletion of
/// each other's owner's account, with 30 days' notice (<see cref="IHouseholdDeletions"/>).
/// </summary>
/// <remarks>
/// Nothing is deleted here: the deletion is D164's, carried out by the worker when its day comes,
/// with its holds. The count is of deletions booked. A household whose owner's account is already
/// gone, or who kept it, is found again each night and passed over by Identity.
/// </remarks>
public sealed class HouseholdPruner(EnrollmentDbContext db, IHouseholdDeletions deletions) : IRetentionPruner
{
    /// <summary>Households handed to Identity at a time.</summary>
    public const int BatchSize = 500;

    public string DataClass => Infrastructure.Retention.DataClass.Household;

    public async Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        long booked = 0;
        Guid after = Guid.Empty;
        List<IdleRow> idle;
        do
        {
            Guid from = after;
            idle = await db.InTransactionAsync(ct => db.Database.SqlQuery<IdleRow>(
                $"""
                 select p.id as "Id", p.owner_user_id as "Owner",
                        coalesce(array_agg(distinct m.user_id) filter (where m.user_id is not null and m.user_id <> p.owner_user_id), array[]::uuid[]) as "Others"
                   from enrollment.family_profile p
                   left join enrollment.family_member m on m.family_profile_id = p.id
                  where p.id > {from}
                    and not exists (select 1 from enrollment.application a
                                     where a.family_profile_id = p.id
                                       and (a.status in ('submitted', 'under_review', 'waitlisted', 'offered')
                                            or greatest(a.started_at, a.submitted_at, a.decided_at, a.withdrawn_at, a.updated_at) >= {before}))
                    and not exists (select 1 from enrollment.enrollment e join enrollment.family_member em on em.id = e.family_member_id
                                     where em.family_profile_id = p.id
                                       and (e.status = 'active' or e.enrolled_at >= {before} or e.ended_at >= {before}
                                            or e.ends_on >= ({before})::date))
                  group by p.id
                  order by p.id
                  limit {BatchSize}
                 """).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
            if (idle.Count == 0)
            {
                break;
            }

            after = idle[^1].Id;
            booked += await deletions.AskIdleAsync(
                [.. idle.Select(h => new IdleHousehold(new UserId(h.Owner), [.. h.Others.Select(o => new UserId(o))]))],
                before, cancellationToken).ConfigureAwait(false);
        }
        while (idle.Count >= BatchSize);

        return booked;
    }

    private sealed record IdleRow(Guid Id, Guid Owner, Guid[] Others);
}

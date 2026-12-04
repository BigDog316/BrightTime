using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Enrollment.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Enrollment.Retention;

/// <summary>
/// Applications past the tenant's <c>application</c> period (D179), counted from their last
/// change: when they were started, submitted, decided, withdrawn or last updated, whichever is
/// latest. Drafts never submitted count from their last edit too.
/// </summary>
/// <remarks>
/// <para>
/// One is held while the enrolment it led to is active, and while it's still open (submitted,
/// under review, waitlisted or offered): it is in someone's queue.
/// </para>
/// <para>
/// One a signed waiver points at can't go, since signatures are append-only evidence (D46). Its
/// contents go instead: the answers, the eligibility result, the priority score and the decision
/// note. Its listing, member, status and dates stay, so the signature still points at something.
/// The rest are deleted with their answers; an enrolment or payment they led to keeps going
/// without the link.
/// </para>
/// </remarks>
public sealed class ApplicationPruner(EnrollmentDbContext db) : IRetentionPruner
{
    public string DataClass => Infrastructure.Retention.DataClass.Application;

    public async Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        long total = 0;
        int picked;
        do
        {
            (int found, int done) = await db.InTransactionAsync(async ct =>
            {
                List<Guid> ids = await db.Database.SqlQuery<Guid>(
                    $"""
                     select a.id as "Value" from enrollment.application a
                      where greatest(a.started_at, a.submitted_at, a.decided_at, a.withdrawn_at, a.updated_at) < {before}
                        and a.status not in ('submitted', 'under_review', 'waitlisted', 'offered')
                        and not exists (select 1 from enrollment.enrollment e where e.application_id = a.id and e.status = 'active')
                        and (not exists (select 1 from enrollment.waiver_signature w where w.application_id = a.id)
                             or a.answers_snapshot <> jsonb_build_object() or a.eligibility_result <> jsonb_build_object() or a.is_eligible is not null
                             or a.priority_score is not null or a.decision_note is not null
                             or exists (select 1 from enrollment.application_answer x where x.application_id = a.id))
                      order by a.created_at
                      limit {RetentionBatches.Size}
                      for update of a skip locked
                     """).ToListAsync(ct).ConfigureAwait(false);
                if (ids.Count == 0)
                {
                    return (0, 0);
                }

                Guid[] gone = [.. ids];
                // A signed one's answers go here; the rest's go with them (on delete cascade).
                await db.Database.ExecuteSqlAsync(
                    $"delete from enrollment.application_answer where application_id = any({gone})", ct).ConfigureAwait(false);
                int deleted = await db.Database.ExecuteSqlAsync(
                    $"""
                     delete from enrollment.application a
                      where a.id = any({gone})
                        and not exists (select 1 from enrollment.waiver_signature w where w.application_id = a.id)
                     """, ct).ConfigureAwait(false);
                int cleared = await db.Database.ExecuteSqlAsync(
                    $"""
                     update enrollment.application
                        set answers_snapshot = jsonb_build_object(), eligibility_result = jsonb_build_object(), is_eligible = null,
                            priority_score = null, decision_note = null
                      where id = any({gone})
                     """, ct).ConfigureAwait(false);
                return (ids.Count, deleted + cleared);
            }, cancellationToken).ConfigureAwait(false);

            picked = found;
            total += done;
        }
        while (picked >= RetentionBatches.Size);

        return total;
    }
}

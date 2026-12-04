using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Attendance.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Attendance.Records;

/// <summary>
/// Attendance past the tenant's <c>attendance</c> period (D178), an enrolment at a time: every
/// record of an enrolment, corrected versions and staff notes with them, once its last meeting
/// started before the period began.
/// </summary>
/// <remarks>
/// Each enrolment pruned leaves a row in <c>attendance.pruned_enrollment</c> saying only that, and
/// how many records went, so the learner's participation built from them is kept rather than
/// recounted from nothing (<see cref="Contracts.IAttendanceQueries.WasPrunedAsync"/>). Devices'
/// sync batches, which hold counts and a device, go on the same period by when they were received.
/// </remarks>
public sealed class AttendancePruner(AttendanceDbContext db) : IRetentionPruner
{
    public string DataClass => Infrastructure.Retention.DataClass.Attendance;

    public async Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        long total = 0;
        int enrolments;
        do
        {
            (int pruned, int records) = await db.InTransactionAsync(async ct =>
            {
                List<Guid> ids = await db.Database.SqlQuery<Guid>(
                    $"""
                     select distinct a.enrollment_id as "Value" from attendance.attendance_record a
                      where a.superseded_by is null and a.occurrence_starts_at < {before}
                        and not exists (select 1 from attendance.attendance_record b
                                         where b.enrollment_id = a.enrollment_id and b.superseded_by is null
                                           and b.occurrence_starts_at >= {before})
                      limit {RetentionBatches.Size}
                     """).ToListAsync(ct).ConfigureAwait(false);
                if (ids.Count == 0)
                {
                    return (0, 0);
                }

                Guid[] gone = [.. ids];
                // One statement, so a correction and the record it superseded go together: the
                // self-reference is checked at the statement's end. A correction keeps its meeting's
                // start, so the cut-off keeps pairs whole, and a meeting recorded since the select
                // above stays (the next sweep sees the enrolment is in use).
                // Not composed over (a data-modifying WITH must be the top level): read as a list.
                List<int> deleted = await db.Database.SqlQuery<int>(
                    $"""
                     with deleted as (
                       delete from attendance.attendance_record
                        where enrollment_id = any({gone}) and occurrence_starts_at < {before}
                       returning tenant_id, enrollment_id),
                     noted as (
                       insert into attendance.pruned_enrollment (enrollment_id, tenant_id, records)
                       select enrollment_id, tenant_id, count(*) from deleted group by enrollment_id, tenant_id
                       on conflict (enrollment_id) do update
                         set records = attendance.pruned_enrollment.records + excluded.records, pruned_at = now())
                     select count(*)::int as "Value" from deleted
                     """).ToListAsync(ct).ConfigureAwait(false);
                return (ids.Count, deleted[0]);
            }, cancellationToken).ConfigureAwait(false);

            enrolments = pruned;
            total += records;
        }
        while (enrolments >= RetentionBatches.Size);

        await RetentionBatches.DeleteAsync(db, ct => db.Database.ExecuteSqlAsync(
            $"""
             delete from attendance.attendance_sync_batch b
              using (select id from attendance.attendance_sync_batch where received_at < {before} limit {RetentionBatches.Size}) old
              where b.id = old.id
             """, ct), cancellationToken).ConfigureAwait(false);
        return total;
    }
}

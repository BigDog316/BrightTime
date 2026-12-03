using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Attendance.Persistence;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Attendance.Privacy;

/// <summary>
/// Attendance in a person's copy (D163): the current record of every meeting on the enrolments
/// their schedule shows (their own, and everyone's on a household they own), with staff's notes
/// decrypted. Records later corrected show as corrected.
/// </summary>
public sealed class AttendanceSubjectData(AttendanceDbContext db, IFieldCipher cipher, ITenantContext tenant, IEnrolmentQueries enrolments) : ISubjectData
{
    public string Name => "attendance";

    public IReadOnlyCollection<string> Covers { get; } = [];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["attendance.attendance_record.recorded_by"] = LeftOutBecause.StaffWork,
        ["attendance.attendance_sync_batch.submitted_by"] = LeftOutBecause.StaffWork,
        ["attendance.checkin_token.consumed_by"] = LeftOutBecause.StaffWork,
        ["attendance.kiosk_device.enrolled_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FamilyEnrolment> theirs = await enrolments.ForPersonAsync(person.Value, cancellationToken).ConfigureAwait(false);
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(person.Value) { Ids = [.. theirs.Select(e => e.EnrollmentId).Distinct()], Decrypt = ["note_enc"] };
        return new SubjectSection(Name, new JsonObject
        {
            ["records"] = await rows.ReadAsync(
                """
                select to_jsonb(r) from attendance.attendance_record r
                 where r.enrollment_id = any(@ids) and r.superseded_by is null
                 order by r.occurrence_starts_at, r.recorded_at
                """, p, cancellationToken).ConfigureAwait(false),
        });
    }
}

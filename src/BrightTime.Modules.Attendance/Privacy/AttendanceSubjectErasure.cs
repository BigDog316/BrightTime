using BrightTime.Infrastructure.Privacy;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Attendance.Privacy;

/// <summary>
/// Attendance is the organisation's record of an enrolment, kept for its funders (Q4), so erasing
/// a person leaves it (D164): Enrollment unlinks the enrolment from them. What staff did stays.
/// </summary>
public sealed class AttendanceSubjectErasure : ISubjectErasure
{
    public string Name => "attendance";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["attendance.attendance_record.recorded_by"] = Erased.StaffWork,
        ["attendance.attendance_sync_batch.submitted_by"] = Erased.StaffWork,
        ["attendance.checkin_token.consumed_by"] = Erased.StaffWork,
        ["attendance.kiosk_device.enrolled_by"] = Erased.StaffWork,
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) => Task.FromResult(0);
}

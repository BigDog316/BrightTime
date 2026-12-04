using BrightTime.SharedKernel.Messaging;

namespace BrightTime.Modules.Attendance.Contracts;

/// <summary>
/// An enrolment's attendance changed: a record made, synced, checked in or corrected (D65). Carries
/// only the enrolment; whoever cares reads what they need through <see cref="IAttendanceQueries"/>.
/// </summary>
public sealed record AttendanceChanged(Guid EnrollmentId) : IModuleMessage
{
    public static string MessageType => "attendance.changed";
}

/// <summary>One meeting's current record for an enrolment: no notes, no device, nothing but what was recorded.</summary>
public sealed record AttendanceFact(DateTimeOffset OccurrenceStartsAt, string State, short? MinutesAttended);

/// <summary>One meeting's current record, as the analytics rollup counts it (D144): whose enrolment, which listing and organisation, and what was recorded.</summary>
public sealed record AttendanceDay(Guid EnrollmentId, Guid ListingId, Guid OrgId, DateTimeOffset OccurrenceStartsAt, string State, short? MinutesAttended);

/// <summary>Attendance for the modules that build on it (the learner's participation first).</summary>
public interface IAttendanceQueries
{
    /// <summary>The enrolment's current records (corrections applied), earliest first.</summary>
    Task<IReadOnlyList<AttendanceFact>> ForEnrollmentAsync(Guid enrollmentId, CancellationToken cancellationToken = default);

    /// <summary>Every current record (corrections applied) of a meeting starting in [<paramref name="from"/>, <paramref name="to"/>), for the nightly rollup (D144).</summary>
    Task<IReadOnlyList<AttendanceDay>> BetweenAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the enrolment's attendance was deleted when its retention period was up (D178): what
    /// was built from it, such as a learner's participation, is then kept rather than recounted.
    /// </summary>
    Task<bool> WasPrunedAsync(Guid enrollmentId, CancellationToken cancellationToken = default);
}

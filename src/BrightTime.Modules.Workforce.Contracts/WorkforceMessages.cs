using BrightTime.SharedKernel.Messaging;

namespace BrightTime.Modules.Workforce.Contracts;

/// <summary>
/// Someone's completion of a county course that awards a badge (D135): they just completed it, or
/// the county has just started awarding the course's badge and their completion still counts.
/// Learning awards the badge on the worker, from the county's issuer, expiring when the completion
/// does (<see cref="ExpiresOn"/>, the last day it counts; null for good). Awarding it twice is
/// harmless: someone who holds the badge, unexpired and unrevoked, isn't given another.
/// </summary>
public sealed record CourseBadgeDue(
    Guid UserId,
    Guid CourseId,
    Guid CourseEnrollmentId,
    Guid BadgeClassId,
    string CourseTitle,
    DateOnly? ExpiresOn) : IModuleMessage
{
    public static string MessageType => "workforce.training.badge_due";
}

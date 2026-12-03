using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Workforce.Privacy;

/// <summary>A mentor's record in their copy (D163): their profile and availability, training and each unit done, gig applications, assignments and hours logged.</summary>
public sealed class WorkforceSubjectData(WorkforceDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectData
{
    public string Name => "mentoring";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "workforce.course_enrollment.user_id",
        "workforce.gig_application.mentor_user_id",
        "workforce.gig_assignment.mentor_user_id",
        "workforce.mentor_availability.mentor_user_id",
        "workforce.mentor_profile.user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["workforce.curriculum.created_by"] = LeftOutBecause.StaffWork,
        ["workforce.curriculum.reviewed_by"] = LeftOutBecause.StaffWork,
        ["workforce.curriculum.submitted_by"] = LeftOutBecause.StaffWork,
        ["workforce.curriculum_adoption.adopted_by"] = LeftOutBecause.StaffWork,
        ["workforce.gig.created_by"] = LeftOutBecause.StaffWork,
        ["workforce.gig_application.decided_by"] = LeftOutBecause.StaffWork,
        ["workforce.gig_assignment.ended_by"] = LeftOutBecause.StaffWork,
        ["workforce.gig_assignment.started_by"] = LeftOutBecause.StaffWork,
        ["workforce.hours_log.approved_by"] = LeftOutBecause.StaffWork,
        ["workforce.hours_log.rejected_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(person.Value);
        return new SubjectSection(Name, new JsonObject
        {
            ["mentor_profile"] = await rows.ReadAsync(
                "select to_jsonb(m) from workforce.mentor_profile m where m.user_id = @person", p, cancellationToken).ConfigureAwait(false),
            ["availability"] = await rows.ReadAsync(
                "select to_jsonb(a) from workforce.mentor_availability a where a.mentor_user_id = @person order by a.day_of_week, a.starts_at_local", p, cancellationToken).ConfigureAwait(false),
            ["training"] = await rows.ReadAsync(
                "select to_jsonb(c) from workforce.course_enrollment c where c.user_id = @person order by c.started_at", p, cancellationToken).ConfigureAwait(false),
            ["training_units_done"] = await rows.ReadAsync(
                """
                select to_jsonb(u) || jsonb_build_object('course_id', c.course_id)
                  from workforce.course_unit_progress u join workforce.course_enrollment c on c.id = u.course_enrollment_id
                 where c.user_id = @person order by u.completed_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["gig_applications"] = await rows.ReadAsync(
                "select to_jsonb(a) from workforce.gig_application a where a.mentor_user_id = @person order by a.applied_at", p, cancellationToken).ConfigureAwait(false),
            ["assignments"] = await rows.ReadAsync(
                "select to_jsonb(a) from workforce.gig_assignment a where a.mentor_user_id = @person order by a.created_at", p, cancellationToken).ConfigureAwait(false),
            ["hours"] = await rows.ReadAsync(
                """
                select to_jsonb(h) from workforce.hours_log h join workforce.gig_assignment a on a.id = h.assignment_id
                 where a.mentor_user_id = @person order by h.worked_on
                """, p, cancellationToken).ConfigureAwait(false),
        });
    }
}

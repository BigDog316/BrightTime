using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Workforce.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Workforce.Privacy;

/// <summary>
/// Mentoring once a person is deleted (D164): their profile, availability, applications and
/// training go, with their picture and certificates. An assignment and its hours stay, as the
/// organisation's record of who helped (pointing at the emptied account).
/// </summary>
public sealed class WorkforceSubjectErasure(WorkforceDbContext db, IMediaLibrary media) : ISubjectErasure
{
    public string Name => "mentoring";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["workforce.course_enrollment.user_id"] = Erased.Deleted,
        ["workforce.gig_application.mentor_user_id"] = Erased.Deleted,
        ["workforce.mentor_availability.mentor_user_id"] = Erased.Deleted,
        ["workforce.mentor_profile.user_id"] = Erased.Deleted,
        ["workforce.gig_assignment.ended_by"] = Erased.Unlinked,
        ["workforce.gig_assignment.started_by"] = Erased.Unlinked,
        ["workforce.gig_assignment.mentor_user_id"] = Erased.Record,
        ["workforce.curriculum.created_by"] = Erased.StaffWork,
        ["workforce.curriculum.reviewed_by"] = Erased.StaffWork,
        ["workforce.curriculum.submitted_by"] = Erased.StaffWork,
        ["workforce.curriculum_adoption.adopted_by"] = Erased.StaffWork,
        ["workforce.gig.created_by"] = Erased.StaffWork,
        ["workforce.gig_application.decided_by"] = Erased.StaffWork,
        ["workforce.hours_log.approved_by"] = Erased.StaffWork,
        ["workforce.hours_log.rejected_by"] = Erased.StaffWork,
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public async Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default)
    {
        List<Guid> pictures = await ErasureSql.IdsAsync(db, person,
            """
            select avatar_media_id as "Value" from workforce.mentor_profile where user_id = @person and avatar_media_id is not null
            union select certificate_media_id from workforce.course_enrollment where user_id = @person and certificate_media_id is not null
            """, cancellationToken).ConfigureAwait(false);
        int changed = await ErasureSql.RunAsync(db, person,
        [
            "update workforce.gig_assignment set started_by = null where started_by = @person",
            "update workforce.gig_assignment set ended_by = null where ended_by = @person",
            "delete from workforce.gig_application where mentor_user_id = @person",
            "delete from workforce.mentor_availability where mentor_user_id = @person",
            "delete from workforce.mentor_profile where user_id = @person",
            "delete from workforce.course_enrollment where user_id = @person",
        ], cancellationToken).ConfigureAwait(false);
        foreach (Guid picture in pictures)
        {
            await media.RemoveIfUnusedAsync(picture, person, cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }
}

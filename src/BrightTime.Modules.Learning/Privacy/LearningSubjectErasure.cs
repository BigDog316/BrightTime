using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Learning.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Learning.Privacy;

/// <summary>
/// A person's learning record, deleted with them (D164): their portfolio and its picture, what
/// they took part in, skills, goals, projects with their pictures, badges (whose check pages then
/// say nothing), playlists and the portfolio files they made. Attendance, which the hours came
/// from, is the organisation's and stays, unlinked.
/// </summary>
public sealed class LearningSubjectErasure(LearningDbContext db, IMediaLibrary media) : ISubjectErasure
{
    public string Name => "learning";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["learning.badge_assertion.recipient_user_id"] = Erased.Deleted,
        ["learning.learner_goal.user_id"] = Erased.Deleted,
        ["learning.learner_profile.user_id"] = Erased.Deleted,
        ["learning.learner_skill.user_id"] = Erased.Deleted,
        ["learning.participation_record.user_id"] = Erased.Deleted,
        ["learning.playlist_enrollment.user_id"] = Erased.Deleted,
        ["learning.portfolio_export.user_id"] = Erased.Deleted,
        ["learning.project.user_id"] = Erased.Deleted,
        ["learning.badge_assertion.awarded_by"] = Erased.StaffWork,
        ["learning.learner_skill.asserted_by"] = Erased.StaffWork,
        ["learning.participation_record.verified_by"] = Erased.StaffWork,
        ["learning.playlist.created_by"] = Erased.StaffWork,
        ["learning.playlist_step_progress.reviewed_by"] = Erased.StaffWork,
        ["learning.project.approved_by"] = Erased.StaffWork,
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public async Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default)
    {
        List<Guid> pictures = await ErasureSql.IdsAsync(db, person,
            """
            select avatar_media_id as "Value" from learning.learner_profile where user_id = @person and avatar_media_id is not null
            union select m.media_id from learning.project_media m join learning.project p on p.id = m.project_id where p.user_id = @person
            union select media_id from learning.portfolio_export where user_id = @person and media_id is not null
            """, cancellationToken).ConfigureAwait(false);
        int changed = await ErasureSql.RunAsync(db, person,
        [
            "delete from learning.portfolio_export where user_id = @person",
            "delete from learning.playlist_enrollment where user_id = @person",
            "delete from learning.badge_assertion where recipient_user_id = @person",
            "delete from learning.project where user_id = @person",
            "delete from learning.learner_skill where user_id = @person",
            "delete from learning.learner_goal where user_id = @person",
            "delete from learning.participation_record where user_id = @person",
            "delete from learning.learner_profile where user_id = @person",
        ], cancellationToken).ConfigureAwait(false);
        foreach (Guid picture in pictures)
        {
            await media.RemoveIfUnusedAsync(picture, person, cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }
}

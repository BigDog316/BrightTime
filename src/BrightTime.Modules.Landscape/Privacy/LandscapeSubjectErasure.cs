using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Landscape.Privacy;

/// <summary>
/// Field work once a person is deleted (D164): their assignments go, and what they recorded about
/// public places stays, as the county's (the observations point at the emptied account). A survey
/// answer was never tied to them, and isn't now.
/// </summary>
public sealed class LandscapeSubjectErasure(LandscapeDbContext db) : ISubjectErasure
{
    public string Name => "field_work";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["landscape.field_assignment.collector_user_id"] = Erased.Deleted,
        ["landscape.field_assignment.supervisor_user_id"] = Erased.Unlinked,
        ["landscape.survey_response.respondent_user_id"] = Erased.Unlinked,
        ["landscape.field_observation.collector_user_id"] = Erased.Record,
        ["landscape.asset.created_by"] = Erased.StaffWork,
        ["landscape.asset.verified_by"] = Erased.StaffWork,
        ["landscape.asset_merge.merged_by"] = Erased.StaffWork,
        ["landscape.asset_photo.reviewed_by"] = Erased.StaffWork,
        ["landscape.asset_photo.uploaded_by"] = Erased.StaffWork,
        ["landscape.census_denominator.loaded_by"] = Erased.StaffWork,
        ["landscape.field_assignment.assigned_by"] = Erased.StaffWork,
        ["landscape.field_campaign.created_by"] = Erased.StaffWork,
        ["landscape.field_observation.reviewed_by"] = Erased.StaffWork,
        ["landscape.survey.created_by"] = Erased.StaffWork,
        ["landscape.transit_feed.loaded_by"] = Erased.StaffWork,
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) =>
        ErasureSql.RunAsync(db, person,
        [
            "update landscape.survey_response set respondent_user_id = null where respondent_user_id = @person",
            "update landscape.field_assignment set supervisor_user_id = null where supervisor_user_id = @person",
            "delete from landscape.field_assignment where collector_user_id = @person",
        ], cancellationToken);
}

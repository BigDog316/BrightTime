using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Landscape.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Landscape.Privacy;

/// <summary>
/// Field collection in a person's copy (D163): the areas they were sent to survey. What they
/// recorded is about places, the county's work; survey answers are anonymous and never linked.
/// </summary>
public sealed class LandscapeSubjectData(LandscapeDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectData
{
    public string Name => "field_work";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "landscape.field_assignment.collector_user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["landscape.asset.created_by"] = LeftOutBecause.StaffWork,
        ["landscape.asset.verified_by"] = LeftOutBecause.StaffWork,
        ["landscape.asset_merge.merged_by"] = LeftOutBecause.StaffWork,
        ["landscape.asset_photo.reviewed_by"] = LeftOutBecause.StaffWork,
        ["landscape.asset_photo.uploaded_by"] = LeftOutBecause.StaffWork,
        ["landscape.census_denominator.loaded_by"] = LeftOutBecause.StaffWork,
        ["landscape.field_assignment.assigned_by"] = LeftOutBecause.StaffWork,
        ["landscape.field_assignment.supervisor_user_id"] = LeftOutBecause.StaffWork,
        ["landscape.field_campaign.created_by"] = LeftOutBecause.StaffWork,
        ["landscape.field_observation.collector_user_id"] = LeftOutBecause.StaffWork,
        ["landscape.field_observation.reviewed_by"] = LeftOutBecause.StaffWork,
        ["landscape.survey.created_by"] = LeftOutBecause.StaffWork,
        ["landscape.survey_response.respondent_user_id"] = LeftOutBecause.Anonymous,
        ["landscape.transit_feed.loaded_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        return new SubjectSection(Name, new JsonObject
        {
            ["assignments"] = await rows.ReadAsync(
                """
                select jsonb_build_object('id', a.id, 'campaign_id', a.campaign_id, 'neighbourhood_id', a.neighbourhood_id, 'state', a.state,
                                          'assigned_at', a.assigned_at, 'started_at', a.started_at, 'submitted_at', a.submitted_at,
                                          'completed_at', a.completed_at, 'review_note', a.review_note)
                  from landscape.field_assignment a where a.collector_user_id = @person order by a.assigned_at
                """, new SubjectParameters(person.Value), cancellationToken).ConfigureAwait(false),
        });
    }
}

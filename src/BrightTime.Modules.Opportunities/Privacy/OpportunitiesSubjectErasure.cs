using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Opportunities.Privacy;

/// <summary>A person's finder, deleted with them (D164): what they saved, their reminders, interests and search settings.</summary>
public sealed class OpportunitiesSubjectErasure(OpportunitiesDbContext db) : ISubjectErasure
{
    public string Name => "finder";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["opportunity.listing_reminder.user_id"] = Erased.Deleted,
        ["opportunity.saved_item.user_id"] = Erased.Deleted,
        ["opportunity.user_interest.user_id"] = Erased.Deleted,
        ["opportunity.user_search_preference.user_id"] = Erased.Deleted,
        ["opportunity.collection.curator_user_id"] = Erased.StaffWork,
        ["opportunity.listing.created_by"] = Erased.StaffWork,
        ["opportunity.listing.reviewed_by"] = Erased.StaffWork,
        ["opportunity.listing.submitted_by"] = Erased.StaffWork,
        ["opportunity.listing_pending_edit.reviewed_by"] = Erased.StaffWork,
        ["opportunity.listing_pending_edit.saved_by"] = Erased.StaffWork,
        ["opportunity.listing_revision.created_by"] = Erased.StaffWork,
        ["opportunity.listing_translation.translated_by"] = Erased.StaffWork,
        ["opportunity.neighbourhood_page.organiser_user_id"] = Erased.StaffWork,
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) =>
        ErasureSql.RunAsync(db, person,
        [
            "delete from opportunity.saved_item where user_id = @person",
            "delete from opportunity.listing_reminder where user_id = @person",
            "delete from opportunity.user_interest where user_id = @person",
            "delete from opportunity.user_search_preference where user_id = @person",
        ], cancellationToken);
}

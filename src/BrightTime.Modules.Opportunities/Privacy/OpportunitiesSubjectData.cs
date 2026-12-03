using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Opportunities.Privacy;

/// <summary>A person's finder in their copy (D163): what they saved, the reminders they set, their interests and their search settings.</summary>
public sealed class OpportunitiesSubjectData(OpportunitiesDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectData
{
    public string Name => "finder";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "opportunity.listing_reminder.user_id",
        "opportunity.saved_item.user_id",
        "opportunity.user_interest.user_id",
        "opportunity.user_search_preference.user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["opportunity.collection.curator_user_id"] = LeftOutBecause.StaffWork,
        ["opportunity.listing.created_by"] = LeftOutBecause.StaffWork,
        ["opportunity.listing.reviewed_by"] = LeftOutBecause.StaffWork,
        ["opportunity.listing.submitted_by"] = LeftOutBecause.StaffWork,
        ["opportunity.listing_pending_edit.reviewed_by"] = LeftOutBecause.StaffWork,
        ["opportunity.listing_pending_edit.saved_by"] = LeftOutBecause.StaffWork,
        ["opportunity.listing_revision.created_by"] = LeftOutBecause.StaffWork,
        ["opportunity.listing_translation.translated_by"] = LeftOutBecause.StaffWork,
        ["opportunity.neighbourhood_page.organiser_user_id"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(person.Value);
        return new SubjectSection(Name, new JsonObject
        {
            ["saved"] = await rows.ReadAsync(
                """
                select to_jsonb(s) || jsonb_build_object('listing', l.title)
                  from opportunity.saved_item s left join opportunity.listing l on l.id = s.listing_id
                 where s.user_id = @person order by s.saved_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["reminders"] = await rows.ReadAsync(
                """
                select to_jsonb(r) || jsonb_build_object('listing', l.title)
                  from opportunity.listing_reminder r left join opportunity.listing l on l.id = r.listing_id
                 where r.user_id = @person order by r.remind_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["interests"] = await rows.ReadAsync(
                "select to_jsonb(i) from opportunity.user_interest i where i.user_id = @person order by i.declared_at", p, cancellationToken).ConfigureAwait(false),
            ["search_settings"] = await rows.ReadAsync(
                "select to_jsonb(s) from opportunity.user_search_preference s where s.user_id = @person", p, cancellationToken).ConfigureAwait(false),
        });
    }
}

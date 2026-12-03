using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Directory.Privacy;

/// <summary>A person's organisations in their copy (D163): memberships, and the clearances recorded for them (status only, as kept).</summary>
public sealed class DirectorySubjectData(DirectoryDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectData
{
    public string Name => "organisations";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "directory.org_membership.user_id",
        "directory.staff_clearance.user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["directory.org_membership.invited_by"] = LeftOutBecause.StaffWork,
        ["directory.organisation.primary_contact_user_id"] = LeftOutBecause.StaffWork,
        ["directory.organisation.reviewed_by"] = LeftOutBecause.StaffWork,
        ["directory.organisation_document.verified_by"] = LeftOutBecause.StaffWork,
        ["directory.organisation_vetting_event.actor_id"] = LeftOutBecause.StaffWork,
        ["directory.staff_clearance.recorded_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(person.Value);
        return new SubjectSection(Name, new JsonObject
        {
            ["memberships"] = await rows.ReadAsync(
                """
                select to_jsonb(m) || jsonb_build_object('organisation', o.display_name)
                  from directory.org_membership m join directory.organisation o on o.id = m.org_id
                 where m.user_id = @person order by m.invited_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["clearances"] = await rows.ReadAsync(
                """
                select to_jsonb(c) || jsonb_build_object('organisation', o.display_name)
                  from directory.staff_clearance c left join directory.organisation o on o.id = c.org_id
                 where c.user_id = @person order by c.recorded_at
                """, p, cancellationToken).ConfigureAwait(false),
        });
    }
}

using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Integrations.Privacy;

/// <summary>
/// Integrations in a person's copy (D163): the notices of security incidents they were sent
/// (D165), with when, and whether they were emailed. What a district filled in is in the household
/// section; imports and the incident register are staff work.
/// </summary>
public sealed class IntegrationsSubjectData(IntegrationsDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectData
{
    public string Name => "integrations";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "integration.security_incident_recipient.user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["integration.import_run.submitted_by"] = LeftOutBecause.StaffWork,
        ["integration.security_incident.opened_by"] = LeftOutBecause.StaffWork,
        ["integration.security_incident.updated_by"] = LeftOutBecause.StaffWork,
        ["integration.security_incident.closed_by"] = LeftOutBecause.StaffWork,
        ["integration.security_incident_district.notified_by"] = LeftOutBecause.StaffWork,
        ["integration.security_incident_notice.drafted_by"] = LeftOutBecause.StaffWork,
        ["integration.security_incident_notice.approved_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        return new SubjectSection(Name, new JsonObject
        {
            ["security_notices"] = await rows.ReadAsync(
                """
                select jsonb_build_object('notice_id', n.id, 'title', i.title, 'body', n.body, 'notified_at', r.notified_at, 'emailed_at', r.emailed_at)
                  from integration.security_incident_recipient r
                  join integration.security_incident_notice n on n.id = r.notice_id
                  join integration.security_incident i on i.id = n.incident_id
                 where r.user_id = @person order by r.notified_at
                """, new SubjectParameters(person.Value), cancellationToken).ConfigureAwait(false),
        });
    }
}

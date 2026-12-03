using BrightTime.Infrastructure.Privacy;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Integrations.Privacy;

/// <summary>
/// Integrations keep nothing about a person but the imports staff ran (D164), the incident
/// register's staff work, and that they were sent a notice of a security incident (D165): kept as
/// the record that they were told. A district's students are Enrollment's.
/// </summary>
public sealed class IntegrationsSubjectErasure : ISubjectErasure
{
    public string Name => "integrations";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["integration.import_run.submitted_by"] = Erased.StaffWork,
        ["integration.security_incident.opened_by"] = Erased.StaffWork,
        ["integration.security_incident.updated_by"] = Erased.StaffWork,
        ["integration.security_incident.closed_by"] = Erased.StaffWork,
        ["integration.security_incident_district.notified_by"] = Erased.StaffWork,
        ["integration.security_incident_notice.drafted_by"] = Erased.StaffWork,
        ["integration.security_incident_notice.approved_by"] = Erased.StaffWork,
        ["integration.security_incident_recipient.user_id"] = "Kept, pointing at the emptied account, as the record that they were told of a security incident.",
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) => Task.FromResult(0);
}

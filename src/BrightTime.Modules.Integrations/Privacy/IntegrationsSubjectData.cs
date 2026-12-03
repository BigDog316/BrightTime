using System.Text.Json.Nodes;
using BrightTime.Infrastructure.Privacy;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Integrations.Privacy;

/// <summary>
/// Integrations in a person's copy (D163): nothing of its own. What a district filled in is in the
/// household section; imports are staff work. This says so for the coverage check.
/// </summary>
public sealed class IntegrationsSubjectData : ISubjectData
{
    public string Name => "integrations";

    public IReadOnlyCollection<string> Covers { get; } = [];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["integration.import_run.submitted_by"] = LeftOutBecause.StaffWork,
    };

    public Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SubjectSection(Name, []));
}

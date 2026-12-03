using BrightTime.Infrastructure.Privacy;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Integrations.Privacy;

/// <summary>Integrations keep nothing about a person but the imports staff ran (D164); a district's students are Enrollment's.</summary>
public sealed class IntegrationsSubjectErasure : ISubjectErasure
{
    public string Name => "integrations";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["integration.import_run.submitted_by"] = Erased.StaffWork,
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) => Task.FromResult(0);
}

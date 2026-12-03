using System.Text.Json.Nodes;
using BrightTime.Infrastructure.Privacy;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Analytics.Privacy;

/// <summary>
/// Analytics in a person's copy (D163): nothing. Its facts are pseudonymous by design (D144) and
/// its requests are staff work; this says so for the coverage check.
/// </summary>
public sealed class AnalyticsSubjectData : ISubjectData
{
    public string Name => "analytics";

    public IReadOnlyCollection<string> Covers { get; } = [];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["analytics.report_run.requested_by"] = LeftOutBecause.StaffWork,
        ["analytics.research_export.approved_by"] = LeftOutBecause.StaffWork,
        ["analytics.research_export.decided_by"] = LeftOutBecause.StaffWork,
        ["analytics.research_export.requested_by"] = LeftOutBecause.StaffWork,
        ["analytics.youth_pseudonym.user_id"] = LeftOutBecause.Anonymous,
    };

    public Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult(new SubjectSection(Name, []));
}

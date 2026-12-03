using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Analytics.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Analytics.Privacy;

/// <summary>
/// The county's statistics, once a person is deleted (D164): the pseudonym that tied their days of
/// taking part together goes, so the rollups that counted them can't lead back to them.
/// </summary>
public sealed class AnalyticsSubjectErasure(AnalyticsDbContext db) : ISubjectErasure
{
    public string Name => "statistics";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["analytics.youth_pseudonym.user_id"] = Erased.Deleted,
        ["analytics.report_run.requested_by"] = Erased.StaffWork,
        ["analytics.research_export.approved_by"] = Erased.StaffWork,
        ["analytics.research_export.decided_by"] = Erased.StaffWork,
        ["analytics.research_export.requested_by"] = Erased.StaffWork,
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) =>
        ErasureSql.RunAsync(db, person, ["delete from analytics.youth_pseudonym where user_id = @person"], cancellationToken);
}

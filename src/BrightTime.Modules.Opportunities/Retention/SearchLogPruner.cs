using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Opportunities.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Opportunities.Retention;

/// <summary>The finder's search log (<c>opportunity.search_event</c>) past the tenant's <c>search_log</c> period (D176).</summary>
public sealed class SearchLogPruner(OpportunitiesDbContext db) : IRetentionPruner
{
    public string DataClass => Infrastructure.Retention.DataClass.SearchLog;

    public Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default) =>
        RetentionBatches.DeleteAsync(db, ct => db.Database.ExecuteSqlAsync(
            $"""
             delete from opportunity.search_event e
              using (select id, occurred_at from opportunity.search_event
                      where occurred_at < {before} limit {RetentionBatches.Size}) old
              where e.id = old.id and e.occurred_at = old.occurred_at
             """, ct), cancellationToken);
}

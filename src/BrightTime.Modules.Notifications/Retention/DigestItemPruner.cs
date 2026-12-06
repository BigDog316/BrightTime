using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Notifications.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Notifications.Retention;

/// <summary>
/// Notifications that waited for a daily email (<c>notify.digest_item</c>) past the tenant's
/// <c>daily_email_item</c> period (D196). The email deletes what it took; this catches what a job
/// that died, or never came, left behind.
/// </summary>
public sealed class DigestItemPruner(NotificationsDbContext db) : IRetentionPruner
{
    public string DataClass => Infrastructure.Retention.DataClass.DailyEmailItem;

    public Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default) =>
        RetentionBatches.DeleteAsync(db, ct => db.Database.ExecuteSqlAsync(
            $"""
             delete from notify.digest_item d
              using (select id from notify.digest_item where created_at < {before} limit {RetentionBatches.Size}) old
              where d.id = old.id
             """, ct), cancellationToken);
}

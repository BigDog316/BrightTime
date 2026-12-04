using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Notifications.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Notifications.Retention;

/// <summary>What was sent where (<c>notify.delivery</c>) past the tenant's <c>notification_delivery</c> period (D176).</summary>
public sealed class DeliveryPruner(NotificationsDbContext db) : IRetentionPruner
{
    public string DataClass => Infrastructure.Retention.DataClass.NotificationDelivery;

    public Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default) =>
        RetentionBatches.DeleteAsync(db, ct => db.Database.ExecuteSqlAsync(
            $"""
             delete from notify.delivery d
              using (select id from notify.delivery where queued_at < {before} limit {RetentionBatches.Size}) old
              where d.id = old.id
             """, ct), cancellationToken);
}

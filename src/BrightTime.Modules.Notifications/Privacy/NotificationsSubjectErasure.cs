using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Notifications.Privacy;

/// <summary>A person's inbox, settings, phones and phone checks, deleted with them (D164); the record of what was sent stays, unlinked.</summary>
public sealed class NotificationsSubjectErasure(NotificationsDbContext db) : ISubjectErasure
{
    public string Name => "notifications";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["notify.notification.user_id"] = Erased.Deleted,
        ["notify.phone_verification.user_id"] = Erased.Deleted,
        ["notify.preference.user_id"] = Erased.Deleted,
        ["notify.push_device.user_id"] = Erased.Deleted,
        ["notify.email_digest.user_id"] = Erased.Deleted,
        ["notify.digest_item.user_id"] = Erased.Deleted,
        ["notify.delivery.user_id"] = Erased.Unlinked,
        ["notify.broadcast.sent_by"] = Erased.StaffWork,
    };

    public Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) =>
        ErasureSql.RunAsync(db, person,
        [
            "update notify.delivery set user_id = null where user_id = @person",
            "delete from notify.notification where user_id = @person",
            "delete from notify.preference where user_id = @person",
            "delete from notify.push_device where user_id = @person",
            "delete from notify.phone_verification where user_id = @person",
            "delete from notify.email_digest where user_id = @person",
            "delete from notify.digest_item where user_id = @person",
        ], cancellationToken);
}

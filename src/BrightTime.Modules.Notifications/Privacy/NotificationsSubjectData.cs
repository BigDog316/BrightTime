using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Notifications.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Notifications.Privacy;

/// <summary>
/// A person's notifications in their copy (D163): the inbox, their settings, the phones that get
/// pushes (never the push address), and what waits for their daily email (D195).
/// </summary>
public sealed class NotificationsSubjectData(NotificationsDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectData
{
    public string Name => "notifications";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "notify.notification.user_id",
        "notify.preference.user_id",
        "notify.push_device.user_id",
        "notify.email_digest.user_id",
        "notify.digest_item.user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["notify.broadcast.sent_by"] = LeftOutBecause.StaffWork,
        ["notify.delivery.user_id"] = LeftOutBecause.Bookkeeping,
        ["notify.phone_verification.user_id"] = LeftOutBecause.Secret,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(person.Value);
        return new SubjectSection(Name, new JsonObject
        {
            ["inbox"] = await rows.ReadAsync(
                "select to_jsonb(n) from notify.notification n where n.user_id = @person order by n.created_at", p, cancellationToken).ConfigureAwait(false),
            ["settings"] = await rows.ReadAsync(
                "select to_jsonb(s) from notify.preference s where s.user_id = @person order by s.notification_kind, s.channel", p, cancellationToken).ConfigureAwait(false),
            ["phones"] = await rows.ReadAsync(
                "select to_jsonb(d) from notify.push_device d where d.user_id = @person order by d.registered_at", p, cancellationToken).ConfigureAwait(false),
            ["daily_email"] = await rows.ReadAsync(
                "select to_jsonb(e) from notify.email_digest e where e.user_id = @person", p, cancellationToken).ConfigureAwait(false),
            ["waiting_for_daily_email"] = await rows.ReadAsync(
                "select to_jsonb(i) from notify.digest_item i where i.user_id = @person order by i.created_at", p, cancellationToken).ConfigureAwait(false),
        });
    }
}

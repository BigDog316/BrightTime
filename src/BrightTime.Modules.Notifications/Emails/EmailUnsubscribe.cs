using System.Security.Cryptography;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Notifications.Contracts;
using BrightTime.Modules.Notifications.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Notifications.Emails;

/// <summary>Which notification emails a link stops: one person's, of one kind or of all (<see cref="EmailUnsubscribe.AllKinds"/>).</summary>
public sealed record UnsubscribeLink(Guid UserId, string Kind);

/// <summary>
/// Stopping a kind of notification email without signing in (D190): the link in every
/// notification email, and the one-click <c>List-Unsubscribe</c> a mail provider follows.
/// </summary>
/// <remarks>
/// <para>
/// A link is the person, the kind and a keyed hash of both under the tenant's data key, so it
/// can't be made for anyone else or any other kind, and needs nothing kept to check it. It does
/// one thing: turns that kind's email off. It doesn't run out: an unsubscribe link in an old email
/// should still work.
/// </para>
/// <para>
/// The token is <c>{user:N}.{kind}.{mac}</c>, the mac the first 16 bytes of the keyed hash, in
/// base64url. A token from another tenant fails the check here, since each tenant's key differs.
/// </para>
/// </remarks>
public sealed class EmailUnsubscribe(NotificationsDbContext db, ITenantContext tenant, IBlindIndexer index)
{
    /// <summary>The query parameter a link carries its token in.</summary>
    public const string TokenParameter = "t";

    /// <summary>The website's page for the link in the email, which asks before it stops anything.</summary>
    public const string PagePath = "unsubscribe";

    /// <summary>The API's one-click address for <c>List-Unsubscribe</c> (RFC 8058), which stops at once.</summary>
    public const string OneClickPath = "api/v1/email/unsubscribe";

    /// <summary>The kind in a daily email's link (D195), which stops every kind: that's what the email is.</summary>
    public const string AllKinds = "all";

    private const int MacBytes = 16;

    public async Task<string> TokenAsync(Guid userId, string kind, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        byte[] mac = await MacAsync(userId, kind, cancellationToken).ConfigureAwait(false);
        return $"{userId:N}.{kind}.{Base64Url(mac)}";
    }

    /// <summary>Whom and what the token is for, when it's whole and was made here; null otherwise.</summary>
    public async Task<UnsubscribeLink?> ReadAsync(string? token, CancellationToken cancellationToken = default)
    {
        string[] parts = (token ?? "").Split('.');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out Guid userId)
            || !(NotificationKinds.UserConfigurable.Contains(parts[1]) || parts[1] == AllKinds) || FromBase64Url(parts[2]) is not { Length: MacBytes } given)
        {
            return null;
        }

        byte[] expected = await MacAsync(userId, parts[1], cancellationToken).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(expected, given) ? new UnsubscribeLink(userId, parts[1]) : null;
    }

    /// <summary>Turns the kind's email off for the person the token names; null when the token isn't good.</summary>
    public async Task<UnsubscribeLink?> ApplyAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (await ReadAsync(token, cancellationToken).ConfigureAwait(false) is not { } link)
        {
            return null;
        }

        // Nobody is signed in, so the account itself can't be read here (it's behind the
        // authenticated-actor policy); its preferences can. A deleted account is kept as a
        // tombstone, so the row always has an account to point at.
        string[] kinds = link.Kind == AllKinds ? [.. NotificationKinds.UserConfigurable] : [link.Kind];
        await db.InTransactionAsync(ct => db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             insert into notify.preference (user_id, tenant_id, notification_kind, channel, is_enabled)
             select {link.UserId}, {tenant.TenantId.Value}, k, {NotificationChannels.Email}, false from unnest({kinds}) as k
             on conflict (user_id, notification_kind, channel) do update set is_enabled = false
             """, ct), cancellationToken).ConfigureAwait(false);
        return link;
    }

    private async Task<byte[]> MacAsync(Guid userId, string kind, CancellationToken cancellationToken)
    {
        byte[] full = await index.ComputeAsync(tenant.TenantId, $"notify.unsubscribe\n{tenant.TenantId.Value:N}\n{userId:N}\n{kind}", cancellationToken).ConfigureAwait(false);
        return full[..MacBytes];
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? FromBase64Url(string value)
    {
        string padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - (padded.Length % 4)) % 4);
        Span<byte> buffer = stackalloc byte[MacBytes + 3];
        return value.Length is > 0 and <= 24 && Convert.TryFromBase64String(padded, buffer, out int written)
            ? buffer[..written].ToArray()
            : null;
    }
}

namespace BrightTime.Modules.Platform.Contracts;

/// <summary>
/// A public API client as other modules see it (D150): never its key. On: enabled and not revoked.
/// Live: on, and not run out (D205). <paramref name="ExpiresOn"/> is its key's last day in the
/// county's time. <paramref name="HasContact"/>: it has a contact address to tell (D206).
/// </summary>
public sealed record ApiClientSummary(Guid Id, string Name, string ClientId, bool IsLive, DateOnly? ExpiresOn = null, bool IsOn = false, bool HasContact = false);

/// <summary>
/// The tenant's public API clients (D149), for what hangs off one: a widget is shown only while
/// its client is live (enabled, not revoked and not run out).
/// </summary>
public interface IApiClientDirectory
{
    Task<IReadOnlyList<ApiClientSummary>> ListClientsAsync(CancellationToken cancellationToken = default);

    Task<ApiClientSummary?> FindClientAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>When partners' keys run out (D205).</summary>
public static class ApiKeyExpiry
{
    /// <summary>How many days before a key's last day the county's organisers are reminded.</summary>
    public const int ReminderDays = 14;
}

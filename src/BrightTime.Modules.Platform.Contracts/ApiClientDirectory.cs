namespace BrightTime.Modules.Platform.Contracts;

/// <summary>A public API client as other modules see it (D150): never its key.</summary>
public sealed record ApiClientSummary(Guid Id, string Name, string ClientId, bool IsLive);

/// <summary>
/// The tenant's public API clients (D149), for what hangs off one: a widget is shown only while
/// its client is live (enabled and not revoked).
/// </summary>
public interface IApiClientDirectory
{
    Task<IReadOnlyList<ApiClientSummary>> ListClientsAsync(CancellationToken cancellationToken = default);

    Task<ApiClientSummary?> FindClientAsync(Guid id, CancellationToken cancellationToken = default);
}

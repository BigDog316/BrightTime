namespace BrightTime.Modules.Integrations.Contracts;

/// <summary>
/// How a public API response is counted (D149, <c>ck_api_request_metric_status</c>): by its
/// class, 2 to 5, with too-many-requests (429) kept apart, so a partner held back by its limit
/// shows as that and not as an error of its own.
/// </summary>
public static class ApiStatusClasses
{
    public const short Throttled = 429;

    public static short Of(int status) => status == StatusTooMany ? Throttled : (short)Math.Clamp(status / 100, 2, 5);

    private const int StatusTooMany = 429;
}

/// <summary>
/// Requests counted in one minute: by whose key (none for anonymous traffic), the route's
/// pattern (never the path, which can carry a slug a partner typed), and the status class.
/// </summary>
public sealed record ApiRequestCount(Guid? ClientId, DateTimeOffset Minute, string Endpoint, short StatusClass, int Count);

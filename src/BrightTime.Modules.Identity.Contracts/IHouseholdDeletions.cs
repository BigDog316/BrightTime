using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Identity.Contracts;

/// <summary>A household nobody has used (D186): its owner, and the accounts of the rest of it.</summary>
public sealed record IdleHousehold(UserId Owner, IReadOnlyList<UserId> Others);

/// <summary>
/// Deleting an idle household's owner's account (D186), for the retention sweep. Enrollment knows
/// the household and when it last applied or was enrolled; Identity knows who has signed in, and
/// books the deletion through D164's.
/// </summary>
public interface IHouseholdDeletions
{
    /// <summary>
    /// Books a deletion of each owner's account, due <c>NoticeDays</c> on, and tells the owner and
    /// the household's other grown-ups; returns how many it booked. A household is passed over when
    /// any of its accounts was made or used (signed in, or a session renewed) since
    /// <paramref name="idleSince"/>, when the owner isn't an active grown-up's account, or when the
    /// owner has asked for anything about their data since then, or has a deletion open.
    /// </summary>
    Task<int> AskIdleAsync(IReadOnlyList<IdleHousehold> households, DateTimeOffset idleSince, CancellationToken cancellationToken = default);
}

/// <summary>
/// The email an idle household's deletion books for each of its grown-ups (D186): the owner, who
/// can keep the account from the website, and the others, whose signing in keeps it too.
/// </summary>
public sealed record IdleHouseholdNotice(Guid RequestId, Guid UserId, bool Owner, DateOnly DeletedOn)
{
    public const string JobType = "identity.idle_household_email";

    /// <summary>One email per deletion and person, however often the sweep is retried.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string UniqueKey => $"{JobType}:{RequestId:N}:{UserId:N}";
}

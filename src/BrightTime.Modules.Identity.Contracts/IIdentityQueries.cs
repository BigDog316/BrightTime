using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Privacy;

namespace BrightTime.Modules.Identity.Contracts;

/// <summary>A verified guardian-of relationship.</summary>
/// <remarks>
/// <see cref="IsChildProfile"/> is true while the account is still a child profile (under 13,
/// managed by the guardian), and false once its owner has claimed it as their own youth account (D35).
/// </remarks>
[YouthData]
public sealed record GuardianRelationship(UserId GuardianUserId, UserId ChildUserId, bool CanEnroll, bool CanViewActivity)
{
    public bool IsChildProfile { get; init; }
}

/// <summary>A live grant of access to one young person's record.</summary>
[YouthData]
public sealed record YouthAccessGrantSummary(
    UserId YouthUserId,
    OrganisationId OrganisationId,
    YouthAccessBasis Basis,
    DateTimeOffset StartsAt,
    DateTimeOffset? EndsAt,
    IReadOnlyList<string> Fields);

/// <summary>
/// Whose consent decides a scope for a young person (D124): a guardian's, for a child account or a
/// teenager a verified guardian manages, and then the live consent's id, if there is one; or their
/// own, for a teenager without a guardian link. As the capability calculator decides it.
/// </summary>
public sealed record ConsentBasis(bool GuardianManaged, Guid? ConsentId);

/// <summary>Where a notification email goes (D190): the account's confirmed address, and its language.</summary>
public sealed record NotificationAddress(string Email, string? Locale)
{
    /// <summary>The address is personal data: kept out of logs and test output.</summary>
    public override string ToString() => $"NotificationAddress {{ Locale = {Locale} }}";
}

/// <summary>The address on an account and whether it's confirmed (D196).</summary>
public sealed record EmailOnFile(string Email, bool Confirmed)
{
    /// <summary>The address is personal data: kept out of logs and test output.</summary>
    public override string ToString() => $"EmailOnFile {{ Confirmed = {Confirmed} }}";
}

/// <summary>
/// What other modules may ask Identity. Deliberately narrow: this is the whole
/// surface, and every method on it is a question the authorisation layer needs
/// answered rather than a way to read user rows.
/// </summary>
public interface IIdentityQueries
{
    Task<YouthCapabilities> GetCapabilitiesAsync(UserId userId, CancellationToken cancellationToken = default);

    /// <summary>Verified, unrevoked guardian links for a guardian.</summary>
    Task<IReadOnlyList<GuardianRelationship>> GetChildrenAsync(UserId guardianUserId, CancellationToken cancellationToken = default);

    Task<bool> IsVerifiedGuardianOfAsync(UserId guardianUserId, UserId childUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether an organisation currently has a reason to see this young
    /// person's record. Returns the grant so the caller can audit the basis.
    /// </summary>
    Task<YouthAccessGrantSummary?> GetYouthAccessAsync(
        OrganisationId organisationId,
        UserId youthUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a contact restriction exists between two accounts, in either
    /// direction. Custody orders and safety plans live here.
    /// </summary>
    Task<bool> IsContactRestrictedAsync(UserId first, UserId second, CancellationToken cancellationToken = default);

    Task<bool> IsMinorAsync(UserId userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The youngest this person can be on <paramref name="day"/>, in whole years, from the month of
    /// birth held in plain text (as if born on its last day): for a minimum age (D138). An adult with
    /// no month held is 18; a young person or child without one is null, and a caller refuses.
    /// </summary>
    Task<int?> GetLeastAgeOnAsync(UserId userId, DateOnly day, CancellationToken cancellationToken = default);

    /// <summary>Whose consent decides <paramref name="scope"/> for this young person, and the guardian's live consent, if any (D124).</summary>
    Task<ConsentBasis> GetConsentBasisAsync(UserId youthUserId, ConsentScope scope, CancellationToken cancellationToken = default);

    /// <summary>The account's roles (<c>youth</c>, <c>network_organiser</c> and so on), to say what someone was acting as.</summary>
    Task<IReadOnlyList<string>> GetRoleNamesAsync(UserId userId, CancellationToken cancellationToken = default);

    /// <summary>The addresses of these adult accounts, for a notice by email (D98). Young people and children are left out.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetAdultEmailsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// The confirmed address of a live adult or young person's account, for a notification they
    /// chose to have by email (D190); null for a child profile, an account that isn't active, or
    /// an address never confirmed. Whether an account under 13 may have one is the caller's to
    /// ask of its capabilities.
    /// </summary>
    Task<NotificationAddress?> GetNotificationAddressAsync(UserId userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The address on a live adult or young person's account, confirmed or not (D196), for the
    /// notification settings to say why email can't come; null when the account has none.
    /// </summary>
    Task<EmailOnFile?> GetEmailOnFileAsync(UserId userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The live adult accounts whose address is one of <paramref name="emails"/> and has been
    /// confirmed, by address, compared without case (D160). An unconfirmed address proves nothing
    /// about who holds it, so it never matches.
    /// </summary>
    Task<IReadOnlyDictionary<string, Guid>> FindAdultsByConfirmedEmailAsync(IReadOnlyCollection<string> emails, CancellationToken cancellationToken = default);

    /// <summary>
    /// The tenant's live accounts whose roles grant <paramref name="permission"/>, such as the
    /// moderators to tell of a critical report (D115). By role, as the sign-in claims are built.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetUsersWithPermissionAsync(string permission, CancellationToken cancellationToken = default);

    /// <summary>
    /// The tenant's live accounts that someone signs in to (D165): adults and young people, not
    /// child profiles, nor accounts deleted or suspended by status. All of them, or only those
    /// among <paramref name="among"/>. For a breach notice.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetLiveAccountIdsAsync(IReadOnlyCollection<Guid>? among = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Writing a youth-access grant. Called by Enrollment, Community and Workforce
/// when a relationship starts or ends.
/// </summary>
public interface IYouthAccessWriter
{
    /// <summary>
    /// Opens or extends a grant. Idempotent on (organisation, youth, basis,
    /// basisRefId) so replaying an enrolment event does not stack grants.
    /// </summary>
    Task GrantAsync(
        OrganisationId organisationId,
        UserId youthUserId,
        YouthAccessBasis basis,
        Guid? basisRefId,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes a grant at the end of its retention grace window rather than
    /// immediately: a provider still needs to run last season's reports.
    /// </summary>
    Task EndAsync(
        OrganisationId organisationId,
        UserId youthUserId,
        YouthAccessBasis basis,
        Guid? basisRefId,
        DateTimeOffset endsAt,
        CancellationToken cancellationToken = default);
}

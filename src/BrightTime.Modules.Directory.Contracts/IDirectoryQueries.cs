using BrightTime.SharedKernel.Geo;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Directory.Contracts;

/// <summary>A live membership of an organisation.</summary>
public sealed record OrganisationMembership(
    OrganisationId OrganisationId,
    UserId UserId,
    string OrgRole,
    DateTimeOffset JoinedAt);

/// <summary>A clearance's status and expiry. Nothing else, by design.</summary>
public sealed record ClearanceState(
    ClearanceKind Kind,
    ClearanceStatus Status,
    DateOnly? ExpiresOn)
{
    /// <summary>
    /// Cleared or conditional, and not past its expiry. A lapsed background
    /// check is not "cleared but stale" — it is not cleared.
    /// </summary>
    public bool IsCurrentOn(DateOnly asOf) =>
        Status is ClearanceStatus.Cleared or ClearanceStatus.Conditional
        && (ExpiresOn is null || ExpiresOn >= asOf);
}

/// <summary>
/// A site as other modules see it. The street address and the transit note are included
/// only when <see cref="IsAddressPublic"/> is true; otherwise they are null and only the
/// neighbourhood identifies where it is. The location is present when it is precise enough
/// for distance search (which never discloses it), and null for a site placed only at its
/// neighbourhood's centre.
/// </summary>
public sealed record SiteSummary(
    Guid SiteId,
    OrganisationId OrganisationId,
    string Name,
    Guid? NeighbourhoodId,
    Coordinate? Location,
    bool IsAddressPublic,
    string? AddressLine1,
    string? AddressLine2,
    string? Locality,
    string? PostalCode,
    string? TransitNote,
    bool? IsWheelchairAccessible,
    bool IsActive);

/// <summary>What other modules may ask Directory.</summary>
public interface IDirectoryQueries
{
    Task<IReadOnlyList<OrganisationMembership>> GetMembershipsAsync(
        UserId userId,
        CancellationToken cancellationToken = default);

    /// <summary>An organisation's active members, owners first: who else can be an adult in a conversation (D53).</summary>
    Task<IReadOnlyList<OrganisationMembership>> GetOrganisationMembersAsync(
        OrganisationId organisationId,
        CancellationToken cancellationToken = default);

    /// <summary>Every active membership with this role at an approved organisation, county-wide: the mentors, say (D129).</summary>
    Task<IReadOnlyList<OrganisationMembership>> GetMembersWithRoleAsync(
        string role,
        CancellationToken cancellationToken = default);

    Task<string?> GetOrganisationRoleAsync(
        OrganisationId organisationId,
        UserId userId,
        CancellationToken cancellationToken = default);

    /// <summary>The job title an active member was given when invited, if any: how D96 names staff without their address.</summary>
    Task<string?> GetMemberTitleAsync(
        OrganisationId organisationId,
        UserId userId,
        CancellationToken cancellationToken = default);

    /// <summary>The sites named, active or not. Callers decide what an inactive site means for them.</summary>
    Task<IReadOnlyList<SiteSummary>> GetSitesAsync(
        IReadOnlyCollection<Guid> siteIds,
        CancellationToken cancellationToken = default);

    /// <summary>An organisation's sites, active ones first, for its own staff to choose from.</summary>
    Task<IReadOnlyList<SiteSummary>> GetOrganisationSitesAsync(
        OrganisationId organisationId,
        CancellationToken cancellationToken = default);

    Task<string?> GetOrganisationNameAsync(
        OrganisationId organisationId,
        CancellationToken cancellationToken = default);

    /// <summary>The organisations' display names, whatever their status, by id (D147).</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetOrganisationNamesAsync(
        IReadOnlyCollection<Guid> organisationIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The organisations that are or were approved (approved or suspended), by id with their
    /// display names (D165): those that may hold families' records, to choose from for a notice.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> GetApprovedOrganisationNamesAsync(CancellationToken cancellationToken = default);

    /// <summary>The organisation's logo (D109), a public media object, whatever its status; null when it has none.</summary>
    Task<Guid?> GetOrganisationLogoAsync(
        OrganisationId organisationId,
        CancellationToken cancellationToken = default);

    Task<OrganisationStatus?> GetStatusAsync(
        OrganisationId organisationId,
        CancellationToken cancellationToken = default);

    /// <summary>Clearance states for one person at one organisation, plus any tenant-wide ones.</summary>
    Task<IReadOnlyList<ClearanceState>> GetClearancesAsync(
        UserId userId,
        OrganisationId? organisationId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether every named clearance is current. The question the
    /// authorisation layer actually asks before letting an adult near youth.
    /// </summary>
    Task<bool> HasCurrentClearancesAsync(
        UserId userId,
        OrganisationId organisationId,
        IReadOnlyList<ClearanceKind> required,
        CancellationToken cancellationToken = default);
}

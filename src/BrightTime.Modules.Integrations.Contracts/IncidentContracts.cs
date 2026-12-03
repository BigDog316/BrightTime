namespace BrightTime.Modules.Integrations.Contracts;

/// <summary>
/// A job (D165): email one district's privacy contact the approved notice about a security
/// incident. Booked by Integrations when the notice is approved; sent by the host, which has the
/// mail server and the county's wording.
/// </summary>
public sealed record IncidentDistrictMail(Guid NoticeId, Guid ConnectionId)
{
    public const string JobType = "integration.incident_district_mail";

    /// <summary>One per notice and district.</summary>
    public string Key => $"{JobType}:{NoticeId:N}:{ConnectionId:N}";
}

/// <summary>A job (D165): email one person the approved families' notice they were sent in the app.</summary>
public sealed record IncidentFamilyMail(Guid NoticeId, Guid UserId)
{
    public const string JobType = "integration.incident_family_mail";

    /// <summary>One per notice and person.</summary>
    public string Key => $"{JobType}:{NoticeId:N}:{UserId:N}";
}

/// <summary>
/// What a district's privacy contact is sent (D165): the incident as the county recorded it, and
/// the notice as approved. <paramref name="DataElements"/> are the incident's kinds of data
/// (<c>ck_incident_elements</c>), for the host to name in the county's language.
/// </summary>
public sealed record IncidentDistrictLetter(
    string To,
    string ContactName,
    string ConnectionName,
    string Title,
    DateTimeOffset DiscoveredAt,
    DateTimeOffset? OccurredFrom,
    DateTimeOffset? OccurredTo,
    IReadOnlyList<string> DataElements,
    string Body);

/// <summary>What a person is emailed of a families' notice (D165): its words; the rest is in the app.</summary>
public sealed record IncidentFamilyLetter(string Title, string Body);

/// <summary>
/// The approved notices of security incidents, as the host's mail jobs read them (D165). Each
/// answers null when there's nothing to send: the notice isn't approved, the district was already
/// told, or the person no longer holds the notice.
/// </summary>
public interface IIncidentNotices
{
    Task<IncidentDistrictLetter?> DistrictLetterAsync(Guid noticeId, Guid connectionId, CancellationToken cancellationToken = default);

    /// <summary>Records that the district was told by email, now.</summary>
    Task MarkDistrictEmailedAsync(Guid noticeId, Guid connectionId, CancellationToken cancellationToken = default);

    Task<IncidentFamilyLetter?> FamilyLetterAsync(Guid noticeId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Records that the person was emailed, now.</summary>
    Task MarkFamilyEmailedAsync(Guid noticeId, Guid userId, CancellationToken cancellationToken = default);
}

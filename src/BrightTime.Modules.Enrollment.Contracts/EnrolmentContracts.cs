using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Modules.Enrollment.Contracts;

/// <summary>An enrolment as other modules see it: whose, where, and whether it is live.</summary>
public sealed record EnrolmentSummary(Guid Id, Guid ListingId, Guid OrgId, Guid FamilyMemberId, string SeatKind, string Status, DateTimeOffset? EndedAt);

/// <summary>
/// One line of a roster: the enrolment, and the young person's display name (first name and last
/// initial) when the family's live share names them; null when it doesn't (D44, D49).
/// </summary>
public sealed record RosterEntry(Guid EnrollmentId, string? DisplayName);

/// <summary>An enrolment of someone on the asking account's family profile.</summary>
public sealed record FamilyEnrolment(Guid EnrollmentId, Guid MemberId, string MemberFirstName, Guid ListingId, string Status);

/// <summary>
/// The family behind an enrolment or a submitted application, as messaging needs it: the account
/// that owns the family profile, and the organisation and listing it concerns (D53).
/// </summary>
public sealed record FamilyContact(Guid OwnerUserId, Guid OrgId, Guid ListingId);

/// <summary>
/// What a report counts about an enrolment (D57): when it began and ended, and the young person's
/// age band on a day, from the month of birth. No name, no date of birth. Reports use the age band
/// only inside suppressed aggregates. <c>YouthUserId</c> is the young person's own account, once
/// the family has linked it (D65), and null until then.
/// </summary>
public sealed record EnrolmentFacts(Guid EnrollmentId, Guid FamilyMemberId, Guid ListingId, Guid OrgId, string Status, DateTimeOffset EnrolledAt, DateTimeOffset? EndedAt, AgeBand AgeBand, Guid? YouthUserId = null);

/// <summary>
/// The young person behind an enrolment, as the analytics rollup needs them (D144): the household
/// member (turned into a pseudonym before anything is stored) and their month of birth (turned into
/// an age band). Nothing else about them.
/// </summary>
public sealed record EnrolmentPerson(Guid EnrollmentId, Guid FamilyMemberId, DateOnly? BirthMonth);

/// <summary>A listing's built-in seats now (D144): their capacity, how many are filled, and who is waiting.</summary>
public sealed record ListingSeats(Guid ListingId, int Capacity, int Filled, IReadOnlyList<EnrolmentPerson> Waitlisted);

/// <summary>Enrolments, for the modules that hang records off them (attendance first).</summary>
/// <summary>What a young person's account has achieved, as eligibility asks it (D67).</summary>
/// <param name="BadgeClasses">The badge classes they hold an unrevoked badge of.</param>
/// <param name="PlaylistsCompleted">The playlists they have completed.</param>
public sealed record Achievements(IReadOnlySet<Guid> BadgeClasses, IReadOnlySet<Guid> PlaylistsCompleted)
{
    public static Achievements None { get; } = new(new HashSet<Guid>(), new HashSet<Guid>());
}

/// <summary>
/// The achievements eligibility rules ask about (D67). Enrollment sits below Learning in the
/// module order, so it states the question here and Learning answers it; a host without Learning
/// answers that nobody has achieved anything, and that no badge or playlist exists.
/// </summary>
public interface IAchievementQueries
{
    Task<Achievements> OfAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>A published (or retired) badge class, or a published (or archived) playlist, of this tenant, by id: its name, or null.</summary>
    Task<string?> NameAsync(string ruleKind, Guid id, CancellationToken cancellationToken = default);
}

public interface IEnrolmentQueries
{
    Task<IReadOnlyList<EnrolmentSummary>> GetAsync(IReadOnlyCollection<Guid> enrollmentIds, CancellationToken cancellationToken = default);

    /// <summary>A listing's active, enrolled (not waitlisted) young people.</summary>
    Task<IReadOnlyList<RosterEntry>> RosterAsync(Guid listingId, CancellationToken cancellationToken = default);

    /// <summary>The enrolments of everyone on <paramref name="ownerUserId"/>'s family profile.</summary>
    Task<IReadOnlyList<FamilyEnrolment>> ForOwnerAsync(Guid ownerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The enrolments a person's schedule shows (D97): everyone's on the family profiles they own,
    /// and their own, as a young person with their own sign-in, on a profile someone else owns.
    /// </summary>
    Task<IReadOnlyList<FamilyEnrolment>> ForPersonAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>The family behind an enrolment, or behind a submitted (never a draft) application; null when there is none.</summary>
    Task<FamilyContact?> FamilyOfAsync(Guid? enrollmentId, Guid? applicationId, CancellationToken cancellationToken = default);

    /// <summary>The accounts owning the family profiles of a listing's active, enrolled young people (D54).</summary>
    Task<IReadOnlyList<Guid>> FamilyOwnersAsync(Guid listingId, CancellationToken cancellationToken = default);

    /// <summary>What reports count about these enrolments, with each young person's age band on <paramref name="asOf"/> (D57).</summary>
    Task<IReadOnlyList<EnrolmentFacts>> FactsAsync(IReadOnlyCollection<Guid> enrollmentIds, DateOnly asOf, CancellationToken cancellationToken = default);

    /// <summary>The household member and month of birth behind each of these enrolments (D144).</summary>
    Task<IReadOnlyList<EnrolmentPerson>> PeopleAsync(IReadOnlyCollection<Guid> enrollmentIds, CancellationToken cancellationToken = default);

    /// <summary>Every listing with built-in seats: capacity and filled summed over its seat pools, and the active waitlist (D144).</summary>
    Task<IReadOnlyList<ListingSeats>> SeatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The family names the young person with this account is known by (D65, D80): those of the
    /// household members linked to it, and of every member of a household it owns, since a teenager
    /// who made their own household may never have linked the member that is them. What a portfolio
    /// shown to the public must not carry.
    /// </summary>
    Task<IReadOnlyList<string>> SurnamesOfAsync(Guid youthUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The accounts to tell about these household members (D165): the owners of their households,
    /// and the members' own accounts where they have one. For a breach notice to the families of a
    /// district's students.
    /// </summary>
    Task<IReadOnlyList<Guid>> HouseholdAccountsAsync(IReadOnlyCollection<Guid> familyMemberIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// The accounts of every household an organisation holds anything of (D165): one with an
    /// enrolment there, ever, or that shares its profile with it; the owners, and members' own
    /// accounts. For a breach notice to the families of these organisations.
    /// </summary>
    Task<IReadOnlyList<Guid>> OrganisationHouseholdAccountsAsync(IReadOnlyCollection<Guid> organisationIds, CancellationToken cancellationToken = default);
}

/// <summary>
/// A student from a district's roster, as Enrollment is asked to find them (D160): the names and
/// day of birth the district gave, and the accounts of the guardians it named, whose confirmed
/// addresses matched. <paramref name="KnownMemberId"/> is the household member an earlier sync
/// matched them to, if any.
/// </summary>
public sealed record RosterCandidate(
    string Key, Guid? KnownMemberId, string FirstName, string LastName, DateOnly? DateOfBirth, IReadOnlyCollection<Guid> GuardianUserIds);

/// <summary>How a <see cref="RosterCandidate"/> came out (D160).</summary>
public static class RosterOutcomes
{
    /// <summary>One young person in a household a named guardian owns or belongs to, by name (and day of birth, if given).</summary>
    public const string Matched = "matched";

    /// <summary>No guardian's household, or no one in them with that name.</summary>
    public const string Unmatched = "unmatched";

    /// <summary>More than one young person fits: nothing is filled in.</summary>
    public const string Ambiguous = "ambiguous";
}

/// <summary>What became of one candidate: the household member, when matched.</summary>
public sealed record RosterMatch(string Key, string Outcome, Guid? MemberId);

/// <summary>What a district says about a matched young person, for the fields its agreement allows (D160).</summary>
public sealed record RosterFacts(Guid MemberId, short? Grade, Guid? SchoolId, bool SetsGrade, bool SetsSchool);

/// <summary>The fields a roster fills in, as <c>enrollment.roster_fact.field</c> names them (D161).</summary>
public static class RosterFields
{
    public const string Grade = "grade";
    public const string School = "school";

    public static readonly string[] All = [Grade, School];
}

/// <summary>
/// Finding the young people a district's roster names among the households families made, and
/// filling in what the district knows (D160). Never makes a household, a member or an account.
/// </summary>
public interface IRosterMatching
{
    /// <summary>Matches each candidate; names are compared without case, accents, spaces or punctuation.</summary>
    Task<IReadOnlyList<RosterMatch>> MatchAsync(IReadOnlyList<RosterCandidate> candidates, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes grade and school where they differ, remembering each as the connection's with what
    /// the family had before (D161); returns the members changed, audited as one event.
    /// </summary>
    Task<IReadOnlyList<Guid>> ApplyAsync(IReadOnlyList<RosterFacts> facts, Guid connectionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes back what <paramref name="connectionId"/> filled in (D161): for the given members, or
    /// all of them when null, and the given <see cref="RosterFields"/>, or both when null. Where the
    /// district's value is still there, the family's is put back; a value the family has changed
    /// since stays. Every record of it is removed. Returns the members whose values were put back,
    /// audited as one event with <paramref name="reason"/>.
    /// </summary>
    Task<IReadOnlyList<Guid>> RestoreAsync(
        Guid connectionId, IReadOnlyCollection<Guid>? memberIds, IReadOnlyCollection<string>? fields, string reason,
        CancellationToken cancellationToken = default);

    /// <summary>How many young people <paramref name="connectionId"/> has filled anything in for.</summary>
    Task<int> CountAppliedAsync(Guid connectionId, CancellationToken cancellationToken = default);
}

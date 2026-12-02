using System.Globalization;
using System.Text;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Enrollment.Family;

/// <summary>
/// Finding a district's students among the households families made (D160). A student is matched
/// only to a young person in a household that one of the guardians the district named owns or
/// belongs to, with the same first and last name, and the same day of birth when the district gave
/// one and the household has it. One fit is a match; two are ambiguous and neither is used. A
/// member an earlier sync matched stays matched while they're still a young person in the
/// household. Nothing is ever created.
/// </summary>
public sealed class RosterMatching(EnrollmentDbContext db, IFieldCipher cipher, ITenantContext tenant, AuditTrail audit, IClock clock) : IRosterMatching
{
    public const string Applied = "enrollment.family_member.roster_applied";

    private static readonly string[] YoungRoles = ["youth", "child"];

    public async Task<IReadOnlyList<RosterMatch>> MatchAsync(IReadOnlyList<RosterCandidate> candidates, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            return [];
        }

        Guid[] guardians = [.. candidates.SelectMany(c => c.GuardianUserIds).Distinct()];
        Guid[] known = [.. candidates.Where(c => c.KnownMemberId is not null).Select(c => c.KnownMemberId!.Value).Distinct()];
        List<FamilyMemberRecord> members = await db.InTransactionAsync(ct =>
            db.FamilyMembers.AsNoTracking()
                .Where(m => YoungRoles.Contains(m.MemberRole)
                            && (known.Contains(m.Id)
                                || db.FamilyProfiles.Any(p => p.Id == m.FamilyProfileId && guardians.Contains(p.OwnerUserId))
                                || db.FamilyMembers.Any(g => g.FamilyProfileId == m.FamilyProfileId && g.MemberRole == "guardian"
                                                             && g.UserId != null && guardians.Contains(g.UserId.Value))))
                .ToListAsync(ct), cancellationToken).ConfigureAwait(false);

        // Who may vouch for each household: its owner and the guardians in it with their own sign-in.
        Guid[] profileIds = [.. members.Select(m => m.FamilyProfileId).Distinct()];
        Dictionary<Guid, HashSet<Guid>> vouchers = await db.InTransactionAsync(async ct =>
        {
            var owners = await db.FamilyProfiles.AsNoTracking().Where(p => profileIds.Contains(p.Id))
                .Select(p => new { p.Id, p.OwnerUserId }).ToListAsync(ct).ConfigureAwait(false);
            var linked = await db.FamilyMembers.AsNoTracking()
                .Where(g => profileIds.Contains(g.FamilyProfileId) && g.MemberRole == "guardian" && g.UserId != null)
                .Select(g => new { g.FamilyProfileId, UserId = g.UserId!.Value }).ToListAsync(ct).ConfigureAwait(false);
            Dictionary<Guid, HashSet<Guid>> byProfile = owners.ToDictionary(o => o.Id, o => new HashSet<Guid> { o.OwnerUserId });
            foreach (var g in linked)
            {
                byProfile[g.FamilyProfileId].Add(g.UserId);
            }

            return byProfile;
        }, cancellationToken).ConfigureAwait(false);

        List<Person> people = [];
        foreach (FamilyMemberRecord m in members)
        {
            string first = await cipher.DecryptAsync(tenant.TenantId, m.FirstNameEnc, cancellationToken).ConfigureAwait(false) ?? "";
            string last = await cipher.DecryptAsync(tenant.TenantId, m.LastNameEnc, cancellationToken).ConfigureAwait(false) ?? "";
            string? dob = await cipher.DecryptAsync(tenant.TenantId, m.DateOfBirthEnc, cancellationToken).ConfigureAwait(false);
            people.Add(new Person(m.Id, vouchers.GetValueOrDefault(m.FamilyProfileId) ?? [], Fold(first), Fold(last),
                DateOnly.TryParseExact(dob, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day) ? day : null));
        }

        List<RosterMatch> results = [];
        foreach (RosterCandidate c in candidates)
        {
            if (c.KnownMemberId is { } knownId && people.Any(p => p.Id == knownId))
            {
                results.Add(new RosterMatch(c.Key, RosterOutcomes.Matched, knownId));
                continue;
            }

            string first = Fold(c.FirstName), last = Fold(c.LastName);
            List<Person> fits = first.Length == 0 || last.Length == 0
                ? []
                :
                [
                    .. people.Where(p => p.Vouchers.Overlaps(c.GuardianUserIds) && p.First == first && p.Last == last
                                         && (c.DateOfBirth is null || p.DateOfBirth is null || p.DateOfBirth == c.DateOfBirth)),
                ];
            results.Add(fits.Count switch
            {
                0 => new RosterMatch(c.Key, RosterOutcomes.Unmatched, null),
                1 => new RosterMatch(c.Key, RosterOutcomes.Matched, fits[0].Id),
                _ => new RosterMatch(c.Key, RosterOutcomes.Ambiguous, null),
            });
        }

        // Two students can't both be one young person: neither is used.
        HashSet<Guid> twice = [.. results.Where(r => r.MemberId is not null).GroupBy(r => r.MemberId!.Value).Where(g => g.Count() > 1).Select(g => g.Key)];
        return [.. results.Select(r => r.MemberId is { } id && twice.Contains(id) ? r with { Outcome = RosterOutcomes.Ambiguous, MemberId = null } : r)];
    }

    public Task<IReadOnlyList<Guid>> ApplyAsync(IReadOnlyList<RosterFacts> facts, Guid connectionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Count == 0 || facts.All(f => !f.SetsGrade && !f.SetsSchool))
        {
            return Task.FromResult<IReadOnlyList<Guid>>([]);
        }

        Dictionary<Guid, RosterFacts> byMember = facts.GroupBy(f => f.MemberId).ToDictionary(g => g.Key, g => g.First());
        Guid[] ids = [.. byMember.Keys];
        DateTimeOffset now = clock.StoredNow();
        return db.InTransactionAsync<IReadOnlyList<Guid>>(async ct =>
        {
            List<FamilyMemberRecord> members = await db.FamilyMembers.Where(m => ids.Contains(m.Id) && YoungRoles.Contains(m.MemberRole))
                .ToListAsync(ct).ConfigureAwait(false);
            List<Guid> changed = [];
            foreach (FamilyMemberRecord m in members)
            {
                RosterFacts f = byMember[m.Id];
                bool grade = f.SetsGrade && f.Grade is not null && m.Grade != f.Grade;
                bool school = f.SetsSchool && f.SchoolId is not null && m.SchoolId != f.SchoolId;
                if (!grade && !school)
                {
                    continue;
                }

                if (grade)
                {
                    m.Grade = f.Grade;
                }

                if (school)
                {
                    m.SchoolId = f.SchoolId;
                }

                m.UpdatedAt = now;
                changed.Add(m.Id);
            }

            if (changed.Count > 0)
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await audit.RecordInTransactionAsync(db, new AuditAccess
                {
                    Action = Applied,
                    SubjectKind = "family_member",
                    SubjectIds = [.. changed],
                    Detail = new Dictionary<string, string>(StringComparer.Ordinal) { ["district_connection"] = connectionId.ToString("D", CultureInfo.InvariantCulture) },
                }, ct).ConfigureAwait(false);
            }

            return changed;
        }, cancellationToken);
    }

    /// <summary>A name as compared: letters and digits only, without accents, folded to one case.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1308:Normalize strings to uppercase",
        Justification = "Both sides are folded the same way and the result is only compared, never shown.")]
    public static string Fold(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "";
        }

        StringBuilder folded = new(name.Length);
        foreach (char ch in name.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(ch))
            {
                folded.Append(ch);
            }
        }

        return folded.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    private sealed record Person(Guid Id, HashSet<Guid> Vouchers, string First, string Last, DateOnly? DateOfBirth);
}

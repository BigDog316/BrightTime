using System.Globalization;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.SharedKernel.Ids;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Enrollment.Privacy;

/// <summary>
/// A person's household once they're deleted (D164). Applications, enrolments, payments and
/// signed waivers are the organisations' records, kept for funders (Q4), so they stay; what
/// identified anyone in a household the person kept goes:
/// <list type="bullet">
///   <item>its contacts, support needs, shares with organisations, a district's filled-in facts,
///   unsent applications and every application's answers;</item>
///   <item>members nothing relies on, and the household itself if nothing does;</item>
///   <item>the rest of each member: names emptied, a date of birth kept only as its month, school,
///   neighbourhood, pronouns and the like cleared.</item>
/// </list>
/// Elsewhere they're unlinked: an enrolment of theirs, and their place in someone else's household.
/// </summary>
/// <remarks>
/// It waits (<see cref="ErasureHolds.Household"/>) while anyone else in a household they keep is
/// enrolled or waiting for a place, since clearing it would take the child's name off a register.
/// A waiver keeps the name typed on it: it's an append-only signed record.
/// </remarks>
public sealed class EnrollmentSubjectErasure(EnrollmentDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectErasure
{
    private const string Owned = "(select id from enrollment.family_profile where owner_user_id = @person)";

    public string Name => "household";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["enrollment.family_profile.owner_user_id"] = Erased.Cleared,
        ["enrollment.profile_share.granted_by_user_id"] = Erased.Deleted,
        ["enrollment.enrollment.youth_user_id"] = Erased.Unlinked,
        ["enrollment.family_member.user_id"] = Erased.Unlinked,
        ["enrollment.application.submitted_by_user_id"] = Erased.Record,
        ["enrollment.waiver_signature.signed_by_user_id"] = Erased.Record,
        ["enrollment.application.decided_by"] = Erased.StaffWork,
        ["enrollment.form_definition.created_by"] = Erased.StaffWork,
    };

    public async Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        await ErasureSql.AnyAsync(db, person,
            """
            select exists (
              select 1 from enrollment.family_member m join enrollment.family_profile p on p.id = m.family_profile_id
               where p.owner_user_id = @person and m.user_id is distinct from @person
                 and (exists (select 1 from enrollment.enrollment e where e.family_member_id = m.id and e.status = 'active')
                   or exists (select 1 from enrollment.application a
                               where a.family_member_id = m.id and a.status in ('submitted','under_review','waitlisted','offered')))) as "Value"
            """, cancellationToken).ConfigureAwait(false)
            ? [ErasureHolds.Household]
            : [];

    public async Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default)
    {
        int changed = await ErasureSql.RunAsync(db, person,
        [
            "update enrollment.enrollment set youth_user_id = null where youth_user_id = @person",
            "update enrollment.family_member set user_id = null where user_id = @person",
            $"delete from enrollment.profile_share where family_profile_id in {Owned} or granted_by_user_id = @person",
            $"delete from enrollment.family_contact where family_profile_id in {Owned}",
            $"delete from enrollment.family_member_support_need s using enrollment.family_member m where m.id = s.family_member_id and m.family_profile_id in {Owned}",
            $"delete from enrollment.roster_fact r using enrollment.family_member m where m.id = r.family_member_id and m.family_profile_id in {Owned}",
            $"""
             delete from enrollment.application a
              where a.status = 'draft' and a.family_profile_id in {Owned}
                and not exists (select 1 from enrollment.waiver_signature w where w.application_id = a.id)
                and not exists (select 1 from enrollment.enrollment e where e.application_id = a.id)
             """,
            $"delete from enrollment.application_answer x using enrollment.application a where a.id = x.application_id and a.family_profile_id in {Owned}",
            $"update enrollment.application set answers_snapshot = jsonb_build_object() where family_profile_id in {Owned} and answers_snapshot <> jsonb_build_object()",
            $"""
             delete from enrollment.family_member m
              where m.family_profile_id in {Owned}
                and not exists (select 1 from enrollment.application a where a.family_member_id = m.id)
                and not exists (select 1 from enrollment.enrollment e where e.family_member_id = m.id)
                and not exists (select 1 from enrollment.waiver_signature w where w.family_member_id = m.id)
             """,
            $"""
             update enrollment.family_member
                set preferred_name = null, pronouns = null, relationship_to_owner = null, school_id = null, neighbourhood_id = null, grade = null
              where family_profile_id in {Owned}
                and (preferred_name is not null or pronouns is not null or relationship_to_owner is not null
                     or school_id is not null or neighbourhood_id is not null or grade is not null)
             """,
            """
            update enrollment.family_profile set household_size = null, primary_language = null, needs_interpreter = false
             where owner_user_id = @person and (household_size is not null or primary_language is not null or needs_interpreter)
            """,
            """
            delete from enrollment.family_profile p
             where p.owner_user_id = @person
               and not exists (select 1 from enrollment.family_member m where m.family_profile_id = p.id)
               and not exists (select 1 from enrollment.application a where a.family_profile_id = p.id)
            """,
        ], cancellationToken).ConfigureAwait(false);
        return changed + await EmptyNamesAsync(person, cancellationToken).ConfigureAwait(false);
    }

    // The members still kept, of households the person kept: no name, and a date of birth only to
    // its month, which the age rules and the county's counts need and which names nobody.
    private async Task<int> EmptyNamesAsync(UserId person, CancellationToken cancellationToken)
    {
        Guid p = person.Value;
        List<KeptMember> members = await db.InTransactionAsync(ct => db.Database.SqlQuery<KeptMember>(
            $"""
             select m.id as "Id", m.date_of_birth_enc as "DateOfBirth"
               from enrollment.family_member m join enrollment.family_profile f on f.id = m.family_profile_id
              where f.owner_user_id = {p}
             """).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        if (members.Count == 0)
        {
            return 0;
        }

        byte[] empty = (await cipher.EncryptAsync(tenant.TenantId, "", cancellationToken).ConfigureAwait(false))!;
        List<(Guid Id, byte[]? DateOfBirth)> cleared = [];
        foreach (KeptMember member in members)
        {
            string? born = await cipher.DecryptAsync(tenant.TenantId, member.DateOfBirth, cancellationToken).ConfigureAwait(false);
            byte[]? month = DateOnly.TryParse(born, CultureInfo.InvariantCulture, out DateOnly day)
                ? await cipher.EncryptAsync(tenant.TenantId, new DateOnly(day.Year, day.Month, 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false)
                : null;
            cleared.Add((member.Id, month ?? member.DateOfBirth));
        }

        return await db.InTransactionAsync(async ct =>
        {
            int count = 0;
            foreach ((Guid id, byte[]? born) in cleared)
            {
                count += await db.Database.ExecuteSqlAsync(
                    $"update enrollment.family_member set first_name_enc = {empty}, last_name_enc = {empty}, date_of_birth_enc = {born} where id = {id}",
                    ct).ConfigureAwait(false);
            }

            return count;
        }, cancellationToken).ConfigureAwait(false);
    }

    private sealed record KeptMember(Guid Id, byte[]? DateOfBirth);
}

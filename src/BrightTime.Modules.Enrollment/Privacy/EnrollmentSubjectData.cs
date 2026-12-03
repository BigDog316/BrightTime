using System.Text.Json;
using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Enrollment.Applications;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.SharedKernel.Ids;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Enrollment.Privacy;

/// <summary>
/// A person's household and applications in their copy (D163). Whoever owns a household profile
/// gets all of it: its members (names and dates of birth decrypted), their support needs, the
/// contacts, what's shared with whom, and every member's applications (answers unsealed),
/// enrolments, waivers signed, payments and what a district filled in. Someone who is only a member
/// of a household gets the household's outline and their own part of it.
/// </summary>
public sealed class EnrollmentSubjectData(EnrollmentDbContext db, IFieldCipher cipher, ITenantContext tenant, SealedAnswers sealedAnswers) : ISubjectData
{
    public string Name => "household";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "enrollment.application.submitted_by_user_id",
        "enrollment.enrollment.youth_user_id",
        "enrollment.family_member.user_id",
        "enrollment.family_profile.owner_user_id",
        "enrollment.profile_share.granted_by_user_id",
        "enrollment.waiver_signature.signed_by_user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["enrollment.application.decided_by"] = LeftOutBecause.StaffWork,
        ["enrollment.form_definition.created_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        Guid id = person.Value;
        List<Guid> members = await db.InTransactionAsync(ct => db.FamilyMembers.AsNoTracking()
            .Where(m => m.UserId == id || db.FamilyProfiles.Any(f => f.Id == m.FamilyProfileId && f.OwnerUserId == id))
            .Select(m => m.Id).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(id) { Ids = members };

        JsonArray applications = await rows.ReadAsync(
            """
            select to_jsonb(a) from enrollment.application a
             where a.family_member_id = any(@ids) or a.submitted_by_user_id = @person order by a.created_at
            """, p, cancellationToken).ConfigureAwait(false);
        foreach (JsonObject application in applications.OfType<JsonObject>())
        {
            // Sensitive answers are sealed in the snapshot (D46); the person's copy has them open.
            if (application["answers_snapshot"] is JsonObject snapshot)
            {
                Dictionary<string, JsonElement> answers = await sealedAnswers.ReadAsync(snapshot.ToJsonString(), cancellationToken).ConfigureAwait(false);
                application["answers_snapshot"] = JsonSerializer.SerializeToNode(answers);
            }
        }

        return new SubjectSection(Name, new JsonObject
        {
            ["households"] = await rows.ReadAsync(
                """
                select to_jsonb(f) || jsonb_build_object('you_own_it', f.owner_user_id = @person)
                  from enrollment.family_profile f
                 where f.owner_user_id = @person
                    or exists (select 1 from enrollment.family_member m where m.family_profile_id = f.id and m.user_id = @person)
                 order by f.created_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["members"] = await rows.ReadAsync(
                "select to_jsonb(m) || jsonb_build_object('is_you', m.user_id is not distinct from @person) from enrollment.family_member m where m.id = any(@ids) order by m.created_at",
                p with { Decrypt = ["first_name_enc", "last_name_enc", "date_of_birth_enc"] }, cancellationToken).ConfigureAwait(false),
            ["support_needs"] = await rows.ReadAsync(
                "select to_jsonb(n) from enrollment.family_member_support_need n where n.family_member_id = any(@ids) order by n.created_at",
                p with { Decrypt = ["detail_enc"] }, cancellationToken).ConfigureAwait(false),
            ["contacts"] = await rows.ReadAsync(
                """
                select to_jsonb(c) from enrollment.family_contact c join enrollment.family_profile f on f.id = c.family_profile_id
                 where f.owner_user_id = @person order by c.sort_order
                """, p with { Decrypt = ["name_enc", "phone_enc", "email_enc"] }, cancellationToken).ConfigureAwait(false),
            ["shared_with_organisations"] = await rows.ReadAsync(
                """
                select to_jsonb(s) from enrollment.profile_share s join enrollment.family_profile f on f.id = s.family_profile_id
                 where f.owner_user_id = @person or s.granted_by_user_id = @person order by s.granted_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["applications"] = applications,
            ["enrolments"] = await rows.ReadAsync(
                "select to_jsonb(e) from enrollment.enrollment e where e.family_member_id = any(@ids) or e.youth_user_id = @person order by e.enrolled_at",
                p, cancellationToken).ConfigureAwait(false),
            ["waivers_signed"] = await rows.ReadAsync(
                """
                select to_jsonb(w) from enrollment.waiver_signature w
                 where w.family_member_id = any(@ids) or w.signed_by_user_id = @person order by w.signed_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["payments"] = await rows.ReadAsync(
                """
                select to_jsonb(i) from enrollment.payment_intent i
                 where i.application_id in (select a.id from enrollment.application a where a.family_member_id = any(@ids))
                    or i.enrollment_id in (select e.id from enrollment.enrollment e where e.family_member_id = any(@ids))
                 order by i.created_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["filled_in_by_a_district"] = await rows.ReadAsync(
                "select to_jsonb(r) from enrollment.roster_fact r where r.family_member_id = any(@ids) order by r.applied_at", p, cancellationToken).ConfigureAwait(false),
        });
    }
}

using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Identity.Rights;

/// <summary>
/// The account in a person's copy (D163): the account itself with its phone and date of birth
/// decrypted, names held as claims, connected sign-ins and passkeys (never their keys), roles,
/// guardian links and parental consents on either side, terms accepted, what a young person may
/// do, which organisations may see their record and why, and their requests.
/// </summary>
public sealed class IdentitySubjectData(IdentityDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectData
{
    public string Name => "account";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "identity.app_user_claim.user_id",
        "identity.app_user_login.user_id",
        "identity.app_user_role.user_id",
        "identity.consent_record.user_id",
        "identity.guardian_link.child_user_id",
        "identity.guardian_link.guardian_user_id",
        "identity.parental_consent.child_user_id",
        "identity.parental_consent.guardian_user_id",
        "identity.subject_request.requested_by_user_id",
        "identity.subject_request.subject_user_id",
        "identity.user_credential.user_id",
        "identity.youth_access_grant.youth_user_id",
        "identity.youth_capability.user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["identity.app_user_role.granted_by"] = LeftOutBecause.StaffWork,
        ["identity.app_user_token.user_id"] = LeftOutBecause.Secret,
        ["identity.guardian_link.verified_by"] = LeftOutBecause.StaffWork,
        ["identity.refresh_token.user_id"] = LeftOutBecause.Secret,
        ["identity.restricted_contact.created_by"] = LeftOutBecause.StaffWork,
        ["identity.restricted_contact.protected_user_id"] = LeftOutBecause.Safety,
        ["identity.restricted_contact.restricted_user_id"] = LeftOutBecause.Safety,
        ["identity.subject_request.handled_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(person.Value);
        return new SubjectSection(Name, new JsonObject
        {
            ["account"] = await rows.ReadAsync(
                "select to_jsonb(u) from identity.app_user u where u.id = @person",
                p with { Decrypt = ["phone_enc", "date_of_birth_enc"] }, cancellationToken).ConfigureAwait(false),
            ["names"] = await rows.ReadAsync(
                "select jsonb_build_object('type', c.claim_type, 'value', c.claim_value) from identity.app_user_claim c where c.user_id = @person order by c.id",
                p, cancellationToken).ConfigureAwait(false),
            ["connected_sign_ins"] = await rows.ReadAsync(
                """
                select jsonb_build_object('provider', l.login_provider, 'name', l.provider_display_name, 'connected_at', l.linked_at)
                  from identity.app_user_login l where l.user_id = @person order by l.linked_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["passkeys"] = await rows.ReadAsync(
                """
                select jsonb_build_object('name', c.friendly_name, 'backed_up', c.is_backed_up, 'created_at', c.created_at,
                                          'last_used_at', c.last_used_at, 'removed_at', c.revoked_at)
                  from identity.user_credential c where c.user_id = @person order by c.created_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["roles"] = await rows.ReadAsync(
                """
                select jsonb_build_object('role', r.name, 'granted_at', ur.granted_at)
                  from identity.app_user_role ur join identity.app_role r on r.id = ur.role_id
                 where ur.user_id = @person order by ur.granted_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["guardian_links"] = await rows.ReadAsync(
                """
                select to_jsonb(l) || jsonb_build_object(
                         'you_are', case when l.guardian_user_id = @person then 'guardian' else 'child' end,
                         'child_name', (select c.claim_value from identity.app_user_claim c
                                         where c.user_id = l.child_user_id and c.claim_type = 'given_name' limit 1))
                  from identity.guardian_link l where @person in (l.guardian_user_id, l.child_user_id) order by l.created_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["parental_consents"] = await rows.ReadAsync(
                """
                select to_jsonb(c) || jsonb_build_object('you_are', case when c.guardian_user_id = @person then 'guardian' else 'child' end)
                  from identity.parental_consent c where @person in (c.guardian_user_id, c.child_user_id) order by c.granted_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["terms_accepted"] = await rows.ReadAsync(
                "select to_jsonb(c) from identity.consent_record c where c.user_id = @person order by c.accepted_at", p, cancellationToken).ConfigureAwait(false),
            ["what_you_may_do"] = await rows.ReadAsync(
                "select to_jsonb(c) from identity.youth_capability c where c.user_id = @person", p, cancellationToken).ConfigureAwait(false),
            ["organisations_that_may_see_your_record"] = await rows.ReadAsync(
                "select to_jsonb(g) from identity.youth_access_grant g where g.youth_user_id = @person order by g.starts_at", p, cancellationToken).ConfigureAwait(false),
            ["requests_about_your_data"] = await rows.ReadAsync(
                """
                select jsonb_build_object('kind', q.kind, 'state', q.state, 'about_your_child', q.subject_user_id <> @person,
                                          'details', q.details, 'answer', q.note, 'asked_at', q.created_at, 'due_at', q.due_at, 'closed_at', q.closed_at)
                  from identity.subject_request q where @person in (q.subject_user_id, q.requested_by_user_id) order by q.created_at
                """, p, cancellationToken).ConfigureAwait(false),
        });
    }
}

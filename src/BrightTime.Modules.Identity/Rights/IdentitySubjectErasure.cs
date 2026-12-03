using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Identity.Rights;

/// <summary>
/// The account once its person is deleted (D164), last of all. Their names, sign-ins, passkeys,
/// tokens, roles, guardian links, consents and terms go, with what young people may do and who may
/// see their record, and every request but deletions. The account itself stays, emptied:
/// <c>status = 'deleted'</c>, no email, phone, password, date of birth or place, a user name that
/// names no one, so whatever others rely on can still point at it.
/// </summary>
/// <remarks>
/// A guardian link that a young person's consent rests on stays, revoked, as part of that record:
/// the consent is the young person's, and says who gave it. It waits while someone is protected from contact with them (<see cref="ErasureHolds.Safety"/>),
/// and while they're the only guardian of a child profile (<see cref="ErasureHolds.ChildProfiles"/>):
/// the child's profile would be left with nobody to look after it.
/// </remarks>
public sealed class IdentitySubjectErasure(IdentityDbContext db) : ISubjectErasure
{
    public const string ModuleName = "account";

    public string Name => ModuleName;

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["identity.app_user_claim.user_id"] = Erased.Deleted,
        ["identity.app_user_login.user_id"] = Erased.Deleted,
        ["identity.app_user_role.user_id"] = Erased.Deleted,
        ["identity.app_user_token.user_id"] = Erased.Deleted,
        ["identity.consent_record.user_id"] = Erased.Deleted,
        ["identity.guardian_link.child_user_id"] = Erased.Deleted,
        ["identity.guardian_link.guardian_user_id"] = "Deleted with the person, but a link a young person's consent rests on is kept, revoked, as part of that record.",
        ["identity.parental_consent.child_user_id"] = Erased.Deleted,
        ["identity.refresh_token.user_id"] = Erased.Deleted,
        ["identity.restricted_contact.protected_user_id"] = Erased.Deleted,
        ["identity.user_credential.user_id"] = Erased.Deleted,
        ["identity.youth_access_grant.youth_user_id"] = Erased.Deleted,
        ["identity.youth_capability.user_id"] = Erased.Deleted,
        ["identity.subject_request.requested_by_user_id"] = "Deleted with the person, but for requests to delete an account, kept as the record that it was done.",
        ["identity.subject_request.subject_user_id"] = "Deleted with the person, but for requests to delete an account, kept as the record that it was done.",
        ["identity.subject_request.handled_by"] = Erased.Unlinked,
        ["identity.restricted_contact.restricted_user_id"] = Erased.Holds,
        ["identity.parental_consent.guardian_user_id"] = Erased.Record,
        ["identity.app_user_role.granted_by"] = Erased.StaffWork,
        ["identity.guardian_link.verified_by"] = Erased.StaffWork,
        ["identity.restricted_contact.created_by"] = Erased.StaffWork,
    };

    public async Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default)
    {
        List<string> holds = [];
        if (await ErasureSql.AnyAsync(db, person,
                """select exists (select 1 from identity.restricted_contact where restricted_user_id = @person and (expires_at is null or expires_at > now())) as "Value" """,
                cancellationToken).ConfigureAwait(false))
        {
            holds.Add(ErasureHolds.Safety);
        }

        if (await ErasureSql.AnyAsync(db, person,
                """
                select exists (
                  select 1 from identity.guardian_link g join identity.app_user c on c.id = g.child_user_id
                   where g.guardian_user_id = @person and g.status = 'verified' and c.account_kind = 'child' and c.deleted_at is null
                     and not exists (select 1 from identity.guardian_link o
                                      where o.child_user_id = g.child_user_id and o.guardian_user_id <> @person and o.status = 'verified')) as "Value"
                """, cancellationToken).ConfigureAwait(false))
        {
            holds.Add(ErasureHolds.ChildProfiles);
        }

        return holds;
    }

    public Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default) =>
        ErasureSql.RunAsync(db, person,
        [
            "delete from identity.app_user_claim where user_id = @person",
            "delete from identity.app_user_login where user_id = @person",
            "delete from identity.app_user_token where user_id = @person",
            "delete from identity.refresh_token where user_id = @person",
            "delete from identity.user_credential where user_id = @person",
            "delete from identity.app_user_role where user_id = @person",
            "delete from identity.consent_record where user_id = @person",
            "delete from identity.parental_consent where child_user_id = @person",
            """
            update identity.guardian_link l
               set status = 'revoked', verified_at = null, revoked_at = coalesce(l.revoked_at, now()), revoked_reason = 'account deleted',
                   can_manage_profile = false, can_enroll = false, can_view_activity = false, is_primary = false,
                   email_token_hash = null, email_token_issued_at = null, email_token_expires_at = null
             where l.guardian_user_id = @person and l.status <> 'revoked'
               and exists (select 1 from identity.parental_consent c where c.guardian_link_id = l.id)
            """,
            """
            delete from identity.guardian_link l
             where (l.guardian_user_id = @person or l.child_user_id = @person)
               and not exists (select 1 from identity.parental_consent c where c.guardian_link_id = l.id)
            """,
            "delete from identity.restricted_contact where protected_user_id = @person",
            "delete from identity.youth_access_grant where youth_user_id = @person",
            "delete from identity.youth_capability where user_id = @person",
            "update identity.subject_request set handled_by = null where handled_by = @person",
            "delete from identity.subject_request where kind <> 'delete' and (subject_user_id = @person or requested_by_user_id = @person)",
            """
            update identity.app_user
               set user_name = 'deleted-' || replace(id::text, '-', ''), normalized_user_name = upper('deleted-' || replace(id::text, '-', '')),
                   email = null, normalized_email = null, email_confirmed = false, password_hash = null,
                   security_stamp = replace(gen_random_uuid()::text, '-', ''), concurrency_stamp = gen_random_uuid()::text,
                   phone_enc = null, phone_blind_index = null, phone_key_id = null, phone_confirmed = false, two_factor_enabled = false,
                   lockout_end = null, access_failed_count = 0, locale = null, date_of_birth_enc = null, birth_month = null, age_band = null,
                   neighbourhood_id = null, home_school_id = null, last_login_at = null, terms_accepted_at = null,
                   suspended_until = null, status = 'deleted', deleted_at = coalesce(deleted_at, now())
             where id = @person
            """,
        ], cancellationToken);
}

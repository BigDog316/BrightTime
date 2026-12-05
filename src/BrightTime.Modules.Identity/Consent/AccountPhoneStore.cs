using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Domain;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Identity.Consent;

/// <summary>
/// The phone on an account (D188), in <c>app_user</c>'s phone columns: encrypted under the
/// tenant's data key, with a keyed hash of the number beside it, and confirmed, since nothing
/// else sets them.
/// </summary>
/// <remarks>
/// Who may have texts is the capability calculator's to say: an adult may; a child profile or an
/// under-13 account never may; a young person whose guardian manages their consents may once the
/// guardian has agreed to messages. A young person's <c>can_receive_sms</c> is worked out again
/// whenever the phone is set or removed.
/// </remarks>
public sealed class AccountPhoneStore(
    IdentityDbContext db,
    Guardianship guardianship,
    IFieldCipher cipher,
    IBlindIndexer index,
    ITenantContext tenant,
    AuditTrail audit,
    IAuditRequestInfo request,
    IClock clock) : IAccountPhones
{
    public const string Confirmed = "account.phone_confirmed";
    public const string Removed = "account.phone_removed";

    public Task<TextEligibility> GetTextEligibilityAsync(UserId user, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            AppUser? account = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == user.Value, ct).ConfigureAwait(false);
            return account is null ? TextEligibility.NotForThisAccount : await EligibilityAsync(account, ct).ConfigureAwait(false);
        }, cancellationToken);

    public Task<AccountPhone?> GetConfirmedAsync(UserId user, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            var found = await db.Users.AsNoTracking()
                .Where(u => u.Id == user.Value && u.PhoneConfirmed && u.PhoneEnc != null)
                .Select(u => new { Sealed = u.PhoneEnc, u.Locale })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            string? number = found is null ? null : await cipher.DecryptAsync(tenant.TenantId, found.Sealed, ct).ConfigureAwait(false);
            return number is null ? null : new AccountPhone(number, found!.Locale);
        }, cancellationToken);

    public Task<Result<bool>> SetConfirmedAsync(UserId user, string number, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(number);
            AppUser? account = await db.Users.FirstOrDefaultAsync(u => u.Id == user.Value, ct).ConfigureAwait(false);
            TextEligibility eligible = account is null ? TextEligibility.NotForThisAccount : await EligibilityAsync(account, ct).ConfigureAwait(false);
            if (eligible != TextEligibility.Allowed)
            {
                return Result<bool>.Failure(Refusal(eligible));
            }

            // To the microsecond, as the database keeps it.
            DateTimeOffset now = clock.UtcNow;
            now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
            account!.PhoneEnc = await cipher.EncryptAsync(tenant.TenantId, number, ct).ConfigureAwait(false);
            account.PhoneBlindIndex = await index.ComputeAsync(tenant.TenantId, number, ct).ConfigureAwait(false);
            account.PhoneConfirmed = true;
            account.UpdatedAt = now;
            db.ConsentRecords.Add(new ConsentRecord
            {
                Id = UuidV7.NewId(),
                TenantId = account.TenantId,
                UserId = account.Id,
                DocumentKind = ConsentDocumentKind.SmsTerms,
                DocumentVersion = TextTerms.Version,
                DocumentHash = TextTerms.Hash,
                AcceptedAt = now,
                IpHash = request.IpHash,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (account.AccountKind != AccountKind.Adult)
            {
                await guardianship.RecomputeCoreAsync(account.Id, ct).ConfigureAwait(false);
            }

            await AuditAsync(Confirmed, account.Id, ct).ConfigureAwait(false);
            return Result<bool>.Success(true);
        }, cancellationToken);

    public Task<bool> RemoveAsync(UserId user, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            AppUser? account = await db.Users.FirstOrDefaultAsync(u => u.Id == user.Value && u.PhoneEnc != null, ct).ConfigureAwait(false);
            if (account is null)
            {
                return false;
            }

            account.PhoneEnc = null;
            account.PhoneBlindIndex = null;
            account.PhoneKeyId = null;
            account.PhoneConfirmed = false;
            account.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (account.AccountKind != AccountKind.Adult)
            {
                await guardianship.RecomputeCoreAsync(account.Id, ct).ConfigureAwait(false);
            }

            await AuditAsync(Removed, account.Id, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>Whether the account could have texts once its phone is confirmed: the calculator's answer, with the phone taken as given.</summary>
    private async Task<TextEligibility> EligibilityAsync(AppUser account, CancellationToken ct)
    {
        if (account.Status != UserStatus.Active || account.AccountKind == AccountKind.Child)
        {
            return TextEligibility.NotForThisAccount;
        }

        if (account.AccountKind == AccountKind.Adult)
        {
            return TextEligibility.Allowed;
        }

        (CapabilityInputs inputs, _) = await guardianship.CapabilityInputsAsync(account, ct).ConfigureAwait(false);
        YouthCapabilities could = YouthCapabilityCalculator.Calculate(inputs with { PhoneConfirmed = true });
        return could.CanReceiveSms ? TextEligibility.Allowed
            : could.IsUnder13 ? TextEligibility.NotForThisAccount
            : TextEligibility.NeedsGuardian;
    }

    internal static Error Refusal(TextEligibility eligible) => eligible == TextEligibility.NeedsGuardian
        ? Error.Forbidden("texts.needs_guardian", "A parent or guardian manages this account's consents, and hasn't agreed to messages.")
        : Error.Forbidden("texts.not_for_this_account", "This account can't have texts.");

    private Task AuditAsync(string action, Guid user, CancellationToken ct) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            SubjectKind = "user",
            SubjectIds = [user],
        }, ct);
}

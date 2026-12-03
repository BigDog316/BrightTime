using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Modules.Identity.Rights;

/// <summary>
/// Asking for an account's deletion (D164), as both the app's API and the website do it (D167):
/// what would hold it now, from every module's <see cref="ISubjectErasure"/>, saved on the request
/// for the asker to see to; then, for one's own account, signing out everywhere, which also ends
/// every website session at its next check (the security stamp changes). Signing in again within
/// the wait is how someone keeps their account.
/// </summary>
/// <remarks>
/// Needs every module's <see cref="ISubjectErasure"/> registered, and <see cref="TokenSessions"/>,
/// which only a host that signs people in has.
/// </remarks>
public sealed class AccountDeletions(
    SubjectRequests requests, IEnumerable<ISubjectErasure> erasures, TokenSessions sessions, ITenantContext tenant)
{
    /// <summary>
    /// Asks for <paramref name="requester"/>'s own account to be deleted or, with
    /// <paramref name="childId"/>, a child profile in their care.
    /// </summary>
    public async Task<Result<SubjectRequestView>> AskAsync(UserId requester, Guid? childId, CancellationToken cancellationToken = default)
    {
        Result<UserId> subject = await requests.SubjectForAsync(requester, childId, cancellationToken).ConfigureAwait(false);
        if (!subject.IsSuccess)
        {
            return Result<SubjectRequestView>.Failure(subject.Error);
        }

        List<string> holds = [];
        foreach (ISubjectErasure module in erasures)
        {
            holds.AddRange(await module.HoldsAsync(subject.Value, cancellationToken).ConfigureAwait(false));
        }

        Result<SubjectRequestView> asked = await requests.AskDeletionAsync(subject.Value, requester, holds, cancellationToken).ConfigureAwait(false);
        if (asked.IsSuccess && subject.Value == requester)
        {
            await sessions.SignOutEverywhereAsync(tenant.TenantId, requester, cancellationToken).ConfigureAwait(false);
        }

        return asked;
    }
}

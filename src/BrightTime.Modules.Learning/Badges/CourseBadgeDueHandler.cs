using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Workforce.Contracts;
using BrightTime.SharedKernel.Messaging;

namespace BrightTime.Modules.Learning.Badges;

/// <summary>A county training completion due its badge (D135): the county's issuer awards it, unless it's held already.</summary>
public sealed class CourseBadgeDueHandler(Badges badges, ISiteAddress site) : IModuleMessageHandler<CourseBadgeDue>
{
    public async Task HandleAsync(CourseBadgeDue message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await badges.AwardForCourseAsync(message, await site.BaseUrlAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }
}

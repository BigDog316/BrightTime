using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Platform.Domain;
using BrightTime.Modules.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Platform.Tenancy;

/// <summary>
/// What a tenant's privacy pages say about it (D168): its name and region, its student-privacy
/// pack, whom to write to, and where its data is kept. The last two are set when the tenant is
/// brought on (runbooks, tenant onboarding); while they're not, the pages say so.
/// </summary>
public sealed record TenantPrivacyFacts(
    string DisplayName, string RegionName, string StudentPrivacyPack, string? PrivacyContactEmail, string? DataLocation)
{
    /// <summary>New York's Education Law 2-d: the parents' bill of rights applies.</summary>
    public bool IsNewYorkEdLaw2d => StudentPrivacyPack == Domain.StudentPrivacyPack.NewYorkEdLaw2D;
}

/// <summary>Reads <see cref="TenantPrivacyFacts"/> for the current tenant. Anyone may: it's what the public pages show.</summary>
public sealed class TenantPrivacy(PlatformDbContext db, ITenantContext tenant)
{
    public Task<TenantPrivacyFacts> GetAsync(CancellationToken cancellationToken = default)
    {
        Guid id = tenant.TenantId.Value;
        return db.InTransactionAsync(ct => db.Tenants.AsNoTracking()
            .Where(t => t.Id == id)
            .Select(t => new TenantPrivacyFacts(t.DisplayName, t.RegionName, t.StudentPrivacyPack, t.PrivacyContactEmail, t.DataLocation))
            .SingleAsync(ct), cancellationToken);
    }
}

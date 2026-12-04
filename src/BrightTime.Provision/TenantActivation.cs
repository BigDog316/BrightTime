using System.Globalization;
using BrightTime.Modules.Identity.Authorization;
using Npgsql;

namespace BrightTime.Provision;

/// <summary>
/// Opens a provisioned tenant's site (D172): checks it's ready, then sets it <c>active</c>.
/// </summary>
internal sealed class TenantActivation(NpgsqlDataSource dataSource)
{
    public const string ActivatedAction = "tenant.activated";

    /// <summary>The fewest network organisers a tenant opens with: several things need a second person.</summary>
    public const int MinimumOrganisers = 2;

    /// <summary>What stands between the tenant and opening, or nothing. Changes nothing.</summary>
    public async Task<IReadOnlyList<string>> MissingAsync(string slug, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await ProvisionDatabase.EnsureBypassAsync(connection, ct).ConfigureAwait(false);
        ProvisionTenant? tenant = await ProvisionDatabase.FindAsync(connection, null, slug, forUpdate: false, ct).ConfigureAwait(false);
        return tenant is null
            ? [$"There's no tenant \"{slug}\"."]
            : await MissingAsync(connection, null, tenant, ct).ConfigureAwait(false);
    }

    /// <summary>Sets the tenant <c>active</c>, or throws <see cref="ProvisionRefusedException"/> with what's missing.</summary>
    public async Task<ProvisionTenant> ActivateAsync(string slug, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await ProvisionDatabase.EnsureBypassAsync(connection, ct).ConfigureAwait(false);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        ProvisionTenant tenant = await ProvisionDatabase.FindAsync(connection, tx, slug, forUpdate: true, ct).ConfigureAwait(false)
            ?? throw new ProvisionRefusedException($"There's no tenant \"{slug}\".");
        IReadOnlyList<string> missing = await MissingAsync(connection, tx, tenant, ct).ConfigureAwait(false);
        if (missing.Count > 0)
        {
            throw new ProvisionRefusedException(missing);
        }

        await using (NpgsqlCommand open = new("update platform.tenant set status = 'active' where id = $1", connection, tx))
        {
            open.Parameters.Add(new NpgsqlParameter { Value = tenant.Id.Value });
            await open.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await ProvisionDatabase.AuditAsync(connection, tx, tenant.Id, ActivatedAction,
            new Dictionary<string, object> { ["slug"] = tenant.Slug, ["from"] = tenant.Status }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return tenant with { Status = "active" };
    }

    private static async Task<IReadOnlyList<string>> MissingAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, ProvisionTenant tenant, CancellationToken ct)
    {
        List<string> missing = [];
        if (tenant.Status != "provisioning")
        {
            // Suspended or archived tenants are reopened deliberately, not by this tool.
            missing.Add($"The tenant is {tenant.Status}; only a tenant being provisioned is activated here.");
        }

        if (tenant.PrimaryHost is null)
        {
            missing.Add("No primary domain: the address in every link and email.");
        }

        await using NpgsqlCommand check = new(
            """
            select t.privacy_contact_email is not null and t.data_location is not null,
                   exists (select 1 from platform.tenant_locale l where l.tenant_id = t.id and l.is_default and l.locale = t.default_locale),
                   exists (select 1 from platform.neighbourhood n where n.tenant_id = t.id and n.kind = 'neighbourhood' and n.boundary is not null),
                   (select count(*) from identity.app_role r where r.tenant_id = t.id and r.name = any($2)),
                   (select count(distinct u.id)
                      from identity.app_user u
                      join identity.app_user_role ur on ur.user_id = u.id
                      join identity.app_role r on r.id = ur.role_id and r.tenant_id = t.id and r.name = $3
                     where u.tenant_id = t.id and u.status = 'active' and u.account_kind = 'adult' and u.deleted_at is null)
              from platform.tenant t
             where t.id = $1
            """, connection, tx);
        check.Parameters.Add(new NpgsqlParameter { Value = tenant.Id.Value });
        check.Parameters.Add(new NpgsqlParameter { Value = BrightTimeRoles.DefaultPermissions.Keys.ToArray() });
        check.Parameters.Add(new NpgsqlParameter { Value = BrightTimeRoles.NetworkOrganiser });
        await using NpgsqlDataReader reader = await check.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);

        if (!reader.GetBoolean(0))
        {
            missing.Add("No privacy contact or data location: the privacy notice shows both (D168).");
        }

        if (!reader.GetBoolean(1))
        {
            missing.Add("The default language isn't one of the tenant's languages.");
        }

        if (!reader.GetBoolean(2))
        {
            missing.Add("No neighbourhood with a boundary: the finder searches by neighbourhood.");
        }

        long roles = reader.GetInt64(3);
        if (roles < BrightTimeRoles.DefaultPermissions.Count)
        {
            missing.Add(string.Create(CultureInfo.InvariantCulture,
                $"{roles} of the {BrightTimeRoles.DefaultPermissions.Count} standard roles exist."));
        }

        long organisers = reader.GetInt64(4);
        if (organisers < MinimumOrganisers)
        {
            missing.Add(string.Create(CultureInfo.InvariantCulture,
                $"{organisers} active network organiser(s); at least {MinimumOrganisers}, since several things need a second person."));
        }

        return missing;
    }
}

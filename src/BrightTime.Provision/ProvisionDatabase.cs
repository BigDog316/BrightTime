using System.Text.Json;
using BrightTime.SharedKernel.Ids;
using Npgsql;

namespace BrightTime.Provision;

/// <summary>A tenant as the tool finds it by slug.</summary>
internal sealed record ProvisionTenant(
    TenantId Id,
    string Slug,
    string DisplayName,
    string Status,
    string DefaultLocale,
    string TimeZone,
    string? PrimaryHost);

/// <summary>What every command shares: the role check, finding a tenant, and the audit row.</summary>
internal static class ProvisionDatabase
{
    /// <summary>Where the tool's audit rows say they came from.</summary>
    public const string Resource = "BrightTime.Provision";

    public static async Task EnsureBypassAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using NpgsqlCommand check = new(
            "select rolsuper or rolbypassrls from pg_roles where rolname = current_user", connection);
        if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
        {
            throw new ProvisionRefusedException(
                "Provisioning must run as a superuser or as brighttime_migrator, which bypass row-level security. " +
                "Add 'Options=-c role=brighttime_migrator' to the connection string of a login that is a member of it.");
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "One of two constants in this class; the slug is a bound parameter.")]
    public static async Task<ProvisionTenant?> FindAsync(
        NpgsqlConnection connection, NpgsqlTransaction? tx, string slug, bool forUpdate, CancellationToken ct)
    {
        await using NpgsqlCommand find = new(forUpdate ? FindForUpdateSql : FindSql, connection, tx);
        find.Parameters.Add(new NpgsqlParameter { Value = slug });
        await using NpgsqlDataReader reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new ProvisionTenant(
            new TenantId(reader.GetGuid(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), await reader.IsDBNullAsync(6, ct).ConfigureAwait(false) ? null : reader.GetString(6));
    }

    private const string FindSql =
        """
        select t.id, t.slug::text, t.display_name, t.status, t.default_locale, t.timezone, d.host::text
          from platform.tenant t
          left join platform.tenant_domain d on d.tenant_id = t.id and d.is_primary
         where t.slug = $1::citext
        """;

    private const string FindForUpdateSql = FindSql + " for update of t";

    /// <summary>
    /// An audit row as the service: the tool has no signed-in user. The database login that ran
    /// it is recorded, which is the nearest thing to who.
    /// </summary>
    public static async Task AuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? tx,
        TenantId tenant,
        string action,
        IReadOnlyDictionary<string, object> detail,
        CancellationToken ct,
        string subjectKind = "tenant",
        Guid? subject = null)
    {
        await using NpgsqlCommand audit = new(
            """
            insert into platform.audit_event (id, tenant_id, actor_kind, action, subject_kind, subject_ids, subject_count, resource, detail)
            values ($1, $2, 'service', $3, $4, array[$5::uuid], 1, $6, $7::jsonb || jsonb_build_object('db_login', session_user::text))
            """, connection, tx);
        audit.Parameters.Add(new NpgsqlParameter { Value = UuidV7.NewId() });
        audit.Parameters.Add(new NpgsqlParameter { Value = tenant.Value });
        audit.Parameters.Add(new NpgsqlParameter { Value = action });
        audit.Parameters.Add(new NpgsqlParameter { Value = subjectKind });
        audit.Parameters.Add(new NpgsqlParameter { Value = subject ?? tenant.Value });
        audit.Parameters.Add(new NpgsqlParameter { Value = Resource });
        audit.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(detail) });
        await audit.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

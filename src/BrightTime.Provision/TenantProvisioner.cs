using System.Text.Json;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Seed;
using BrightTime.Seed.Kettle;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Npgsql;

namespace BrightTime.Provision;

/// <summary>What <see cref="TenantProvisioner.CreateAsync"/> wrote.</summary>
internal sealed record ProvisionedTenant(
    TenantId Id,
    string Slug,
    int Areas,
    int Districts,
    int Schools,
    int Terms,
    int Roles,
    int Organisers,
    IReadOnlyList<string> SchoolsWithoutNeighbourhood);

/// <summary>
/// Writes a new tenant from a <see cref="TenantFile"/> (D172): every row in one transaction, the
/// tenant left <c>provisioning</c>, so its site answers 503 until it's activated.
/// </summary>
/// <remarks>
/// Like the seed and the migrator, it spans a whole tenant, so it connects as a role that
/// bypasses row-level security (a superuser, or a login with <c>Options=-c role=brighttime_migrator</c>)
/// and refuses anything else. It never changes a tenant that exists: a slug or a host in use is
/// refused, and nothing is written.
/// </remarks>
internal sealed class TenantProvisioner(NpgsqlDataSource dataSource)
{
    public const string ProvisionedAction = "tenant.provisioned";

    /// <summary>
    /// Everything wrong with the file, the database's checks included: the slug and the hosts are
    /// free, and every boundary is a valid shape in longitude and latitude. Writes nothing.
    /// </summary>
    public async Task<IReadOnlyList<string>> CheckAsync(TenantFile file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        List<string> problems = [.. TenantFileRules.Problems(file)];

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await ProvisionDatabase.EnsureBypassAsync(connection, ct).ConfigureAwait(false);

        await using (NpgsqlCommand slug = new("select 1 from platform.tenant where slug = $1::citext", connection))
        {
            slug.Parameters.Add(new NpgsqlParameter { Value = file.Slug });
            if (await slug.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
            {
                problems.Add($"slug \"{file.Slug}\" is already a tenant's. This tool only makes new ones.");
            }
        }

        await using (NpgsqlCommand hosts = new(
            "select host::text from platform.tenant_domain where host = any($1::citext[]) order by 1", connection))
        {
            hosts.Parameters.Add(new NpgsqlParameter { Value = file.Domains.ToArray() });
            await using NpgsqlDataReader reader = await hosts.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                problems.Add($"domains: \"{reader.GetString(0)}\" is already another tenant's.");
            }
        }

        // Each on its own, outside a transaction, so one PostGIS can't read doesn't stop the rest.
        foreach (TenantArea area in file.Areas.Where(a => a.Boundary is { ValueKind: JsonValueKind.Object }))
        {
            if (await BoundaryProblemAsync(connection, area.Boundary!.Value, ct).ConfigureAwait(false) is { } problem)
            {
                problems.Add($"areas[\"{area.Code}\"]: boundary {problem}");
            }
        }

        return problems;
    }

    /// <summary>Writes the tenant, or throws <see cref="ProvisionRefusedException"/> having written nothing.</summary>
    public async Task<ProvisionedTenant> CreateAsync(TenantFile file, CancellationToken ct)
    {
        IReadOnlyList<string> problems = await CheckAsync(file, ct).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            throw new ProvisionRefusedException(problems);
        }

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        try
        {
            ProvisionedTenant made = await WriteAsync(connection, tx, file, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return made;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Checked above; someone else took the slug or a host meanwhile.
            throw new ProvisionRefusedException([$"The slug or a host was taken while this ran ({ex.ConstraintName}). Nothing was written."]);
        }
    }

    internal static async Task<string?> BoundaryProblemAsync(NpgsqlConnection connection, JsonElement boundary, CancellationToken ct)
    {
        await using NpgsqlCommand command = new(
            """
            select st_isvalidreason(g), st_xmin(g) >= -180 and st_xmax(g) <= 180 and st_ymin(g) >= -90 and st_ymax(g) <= 90
              from (select st_setsrid(st_geomfromgeojson($1), 4326) as g) shape
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = boundary.GetRawText() });
        try
        {
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            string reason = reader.GetString(0);
            if (reason != "Valid Geometry")
            {
                return $"isn't a valid shape: {reason}.";
            }

            return reader.GetBoolean(1) ? null : "has coordinates outside longitude -180 to 180 and latitude -90 to 90. Is it in WGS 84, longitude first?";
        }
        catch (PostgresException ex)
        {
            return $"isn't GeoJSON PostGIS can read: {ex.MessageText}.";
        }
    }

    private static async Task<ProvisionedTenant> WriteAsync(NpgsqlConnection connection, NpgsqlTransaction tx, TenantFile file, CancellationToken ct)
    {
        TenantId tenant = TenantId.New();
        Guid t = tenant.Value;
        Locale[] locales = [.. file.Locales.Select(code => Locale.TryFromCode(code, out Locale l) ? l : throw new InvalidOperationException(code))];

        await RunAsync(connection, tx,
            [Row("""
                 insert into platform.tenant (id, slug, display_name, region_name, region_kind, default_locale, timezone, status,
                                              student_privacy_pack, min_cell_size, privacy_contact_email, data_location, distance_unit)
                 values ($1, $2, $3, $4, $5, $6, $7, 'provisioning', $8, $9, $10, $11, $12)
                 """, t, file.Slug, file.DisplayName.Trim(), file.RegionName.Trim(), file.RegionKind, file.DefaultLocale, file.Timezone,
                file.StudentPrivacyPack, file.MinCellSize, file.PrivacyContactEmail!.Trim(), file.DataLocation!.Trim(), file.DistanceUnit)], ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [.. file.Domains.Select((host, i) => Row(
                "insert into platform.tenant_domain (tenant_id, host, is_primary) values ($1, $2, $3)", t, host, i == 0))], ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [.. locales.Select((l, i) => Row(
                """
                insert into platform.tenant_locale (tenant_id, locale, is_default, is_rtl, ts_config, sort_order)
                values ($1, $2, $3, $4, $5, $6)
                """, t, l.Code, l.Code == file.DefaultLocale, l.IsRightToLeft, l.TextSearchConfig, (short)i))], ct).ConfigureAwait(false);

        Dictionary<string, Guid> areaIds = await WriteGeographyAsync(connection, tx, t, file, ct).ConfigureAwait(false);
        IReadOnlyList<string> outside = await WriteSchoolsAsync(connection, tx, t, file, areaIds, ct).ConfigureAwait(false);
        int terms = await WriteTaxonomyAsync(connection, tx, t, file, ct).ConfigureAwait(false);
        int roles = await WriteRolesAndOrganisersAsync(connection, tx, t, file, ct).ConfigureAwait(false);

        ProvisionedTenant made = new(tenant, file.Slug, file.Areas.Count, file.Districts.Count, file.Schools.Count, terms, roles,
            DistinctOrganisers(file).Count, outside);
        await ProvisionDatabase.AuditAsync(connection, tx, tenant, ProvisionedAction, new Dictionary<string, object>
        {
            ["slug"] = made.Slug,
            ["areas"] = made.Areas,
            ["districts"] = made.Districts,
            ["schools"] = made.Schools,
            ["organisers"] = made.Organisers,
        }, ct).ConfigureAwait(false);
        return made;
    }

    private static async Task<Dictionary<string, Guid>> WriteGeographyAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid t, TenantFile file, CancellationToken ct)
    {
        Dictionary<string, TenantArea> byCode = file.Areas.ToDictionary(a => a.Code, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Guid> ids = file.Areas.ToDictionary(a => a.Code, _ => UuidV7.NewId(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> depth = file.Areas.ToDictionary(a => a.Code, a => Depth(a), StringComparer.OrdinalIgnoreCase);

        // Parents first, for the foreign key.
        await RunAsync(connection, tx,
            [.. file.Areas.OrderBy(a => depth[a.Code]).Select(a => Row(
                """
                insert into platform.neighbourhood (id, tenant_id, parent_id, code, kind, boundary, source)
                values ($1, $2, $3::uuid, $4, $5, st_multi(st_setsrid(st_geomfromgeojson($6::text), 4326))::geography, 'tenant-file')
                """, ids[a.Code], t, a.Parent is { } p ? ids[p] : null, a.Code, a.Kind, a.Boundary?.GetRawText()))], ct).ConfigureAwait(false);

        // A place without a boundary of its own is the union of its children's, deepest first, so
        // a county over municipalities over neighbourhoods fills in from the bottom.
        foreach (IGrouping<int, TenantArea> level in file.Areas.Where(a => a.Boundary is null)
                     .GroupBy(a => depth[a.Code]).OrderByDescending(g => g.Key))
        {
            await RunAsync(connection, tx,
                [Row("""
                     update platform.neighbourhood m
                        set boundary = u.shape::geography
                       from (select parent_id, st_multi(st_collectionextract(st_union(boundary::geometry), 3)) as shape
                               from platform.neighbourhood
                              where tenant_id = $1 and boundary is not null
                              group by parent_id) u
                      where m.id = u.parent_id and m.boundary is null and m.id = any($2)
                     """, t, level.Select(a => ids[a.Code]).ToArray())], ct).ConfigureAwait(false);
        }

        await RunAsync(connection, tx,
            [Row("""
                 update platform.neighbourhood
                    set centroid = st_centroid(boundary::geometry)::geography,
                        land_area_sqkm = round((st_area(boundary) / 1e6)::numeric, 3)
                  where tenant_id = $1 and boundary is not null
                 """, t)], ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [.. file.Areas.SelectMany(a => a.Name.Select(n => Row(
                "insert into platform.neighbourhood_name (neighbourhood_id, locale, name) values ($1, $2, $3)",
                ids[a.Code], n.Key, n.Value.Trim())))], ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [.. file.Districts.Select(d => Row(
                """
                insert into platform.school_district (id, tenant_id, name, nces_lea_id, boundary)
                select $1, $2, $3, $4::text, st_multi(st_collectionextract(st_union(boundary::geometry), 3))::geography
                  from platform.neighbourhood where id = any($5)
                """, UuidV7.NewId(), t, d.Name.Trim(), d.NcesId, d.Areas.Select(c => ids[c]).ToArray()))], ct).ConfigureAwait(false);

        return ids;

        int Depth(TenantArea area)
        {
            int n = 0;
            for (string? up = area.Parent; up is not null; up = byCode[up].Parent)
            {
                n++;
            }

            return n;
        }
    }

    private static async Task<IReadOnlyList<string>> WriteSchoolsAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid t, TenantFile file, Dictionary<string, Guid> areaIds, CancellationToken ct)
    {
        // A school's neighbourhood is the one named, or the smallest that covers it.
        await RunAsync(connection, tx,
            [.. file.Schools.Select(s => Row(
                """
                insert into platform.school (id, tenant_id, district_id, name, nces_school_id, grade_min, grade_max, location, neighbourhood_id)
                select $1, $2, (select id from platform.school_district where tenant_id = $2 and name = $3::text), $4, $5::text, $6::smallint, $7::smallint, p.point,
                       coalesce($10::uuid, (select n.id from platform.neighbourhood n
                                       where n.tenant_id = $2 and n.kind = 'neighbourhood' and st_covers(n.boundary, p.point)
                                       order by n.land_area_sqkm, n.code limit 1))
                  from (select st_setsrid(st_makepoint($8, $9), 4326)::geography as point) p
                """, UuidV7.NewId(), t, s.District?.Trim(), s.Name.Trim(), s.NcesId, s.GradeMin, s.GradeMax, s.Location[0], s.Location[1],
                s.Area is { } a ? areaIds[a] : null))], ct).ConfigureAwait(false);

        List<string> outside = [];
        await using NpgsqlCommand unplaced = new(
            "select name from platform.school where tenant_id = $1 and neighbourhood_id is null order by name", connection, tx);
        unplaced.Parameters.Add(new NpgsqlParameter { Value = t });
        await using NpgsqlDataReader reader = await unplaced.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            outside.Add(reader.GetString(0));
        }

        return outside;
    }

    /// <summary>
    /// The standard categories, interests and accommodations, with ids of the tenant's own and
    /// names in the tenant's languages.
    /// </summary>
    private static async Task<int> WriteTaxonomyAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid t, TenantFile file, CancellationToken ct)
    {
        IReadOnlyList<SeedTerm> terms = KettleTaxonomy.Terms();
        Dictionary<Guid, Guid> ids = terms.ToDictionary(x => x.Id, _ => UuidV7.NewId());

        await RunAsync(connection, tx,
            [.. terms.OrderBy(x => x.ParentId is not null).Select(x => Row(
                """
                insert into platform.taxonomy_term (id, tenant_id, vocabulary, parent_id, code, sort_order, is_interest)
                values ($1, $2, $3, $4::uuid, $5, $6, $7)
                """, ids[x.Id], t, x.Vocabulary, x.ParentId is { } p ? ids[p] : null, x.Code, x.SortOrder, x.IsInterest))], ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [.. terms.SelectMany(x => x.Names.Where(n => file.Locales.Contains(n.Key, StringComparer.Ordinal)).Select(n => Row(
                "insert into platform.taxonomy_term_name (term_id, locale, name) values ($1, $2, $3)",
                ids[x.Id], n.Key, n.Value)))], ct).ConfigureAwait(false);

        return terms.Count;
    }

    /// <summary>
    /// A role for each in <see cref="BrightTimeRoles"/> with its permissions, and the organisers'
    /// accounts: no password, the address not yet confirmed. The invitation's link sets both.
    /// </summary>
    private static async Task<int> WriteRolesAndOrganisersAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid t, TenantFile file, CancellationToken ct)
    {
        Dictionary<string, Guid> roles = BrightTimeRoles.DefaultPermissions.Keys.ToDictionary(r => r, _ => UuidV7.NewId(), StringComparer.Ordinal);

        await RunAsync(connection, tx,
            [.. roles.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => Row(
                """
                insert into identity.app_role (id, tenant_id, name, normalized_name, concurrency_stamp, is_system)
                values ($1, $2, $3, upper($3), $4, true)
                """, r.Value, t, r.Key, Guid.NewGuid().ToString("N")))], ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [.. BrightTimeRoles.DefaultPermissions.SelectMany(r => r.Value.Select(p => Row(
                "insert into identity.app_role_claim (role_id, claim_type, claim_value) values ($1, $2, $3)",
                roles[r.Key], BrightTimeClaims.Permission, p)))], ct).ConfigureAwait(false);

        IReadOnlyList<string> organisers = DistinctOrganisers(file);
        Dictionary<string, Guid> users = organisers.ToDictionary(e => e, _ => UuidV7.NewId(), StringComparer.OrdinalIgnoreCase);
        await RunAsync(connection, tx,
            [.. organisers.Select(e => Row(
                """
                insert into identity.app_user
                  (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed,
                   security_stamp, concurrency_stamp, account_kind, status)
                values ($1, $2, $3, upper($3), $3, upper($3), false, $4, $5, 'adult', 'active')
                """, users[e], t, e, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")))], ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [.. organisers.Select(e => Row(
                "insert into identity.app_user_role (user_id, role_id) values ($1, $2)",
                users[e], roles[BrightTimeRoles.NetworkOrganiser]))], ct).ConfigureAwait(false);

        return roles.Count;
    }

    private static IReadOnlyList<string> DistinctOrganisers(TenantFile file) =>
        [.. file.Organisers.Select(e => e.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Runs the rows in batches of 500, and says how many rows they changed.</summary>
    internal static async Task<int> RunAsync(NpgsqlConnection connection, NpgsqlTransaction tx, IReadOnlyList<NpgsqlBatchCommand> rows, CancellationToken ct)
    {
        const int chunk = 500;
        int changed = 0;
        for (int offset = 0; offset < rows.Count; offset += chunk)
        {
            await using NpgsqlBatch batch = new(connection, tx);
            foreach (NpgsqlBatchCommand row in rows.Skip(offset).Take(chunk))
            {
                batch.BatchCommands.Add(row);
            }

            changed += await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return changed;
    }

    internal static NpgsqlBatchCommand Row(string sql, params object?[] values)
    {
        NpgsqlBatchCommand command = new(sql);
        foreach (object? value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        return command;
    }
}

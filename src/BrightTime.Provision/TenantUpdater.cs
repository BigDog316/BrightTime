using System.Globalization;
using System.Text.Json;
using BrightTime.Seed;
using BrightTime.Seed.Kettle;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Npgsql;
using static BrightTime.Provision.TenantProvisioner;

namespace BrightTime.Provision;

/// <summary>
/// What <see cref="TenantUpdater.UpdateAsync"/> found, and whether it was written: every
/// difference between the tenant before and after, in the file's terms, and what the operator
/// should know besides (why something was retired, who chose a language that's gone).
/// </summary>
internal sealed record TenantUpdate(TenantId Id, string Slug, IReadOnlyList<string> Changes, IReadOnlyList<string> Notes, bool Written);

/// <summary>
/// Brings an existing tenant into line with its tenant file (D174): its settings, domains,
/// languages, places, districts and schools.
/// </summary>
/// <remarks>
/// <para>
/// Everything is done in one transaction, and the changes are read off the database before and
/// after, so <c>plan</c> (rolled back) lists exactly what <c>update</c> (committed) writes.
/// </para>
/// <para>
/// Places are matched by code; districts and schools by NCES id, else by name, so one with an
/// NCES id can be renamed. Something left out of the file is removed if nothing refers to it.
/// A place or school something does refer to (a site, a person's home, a page) is retired
/// instead: it drops out of the finder and the pickers, and what refers to it still does. A
/// district can't be retired, so one still referred to stops the update.
/// </para>
/// <para>
/// The slug finds the tenant and never changes. The time zone changes only before the tenant
/// opens: bookings, sessions and nightly jobs are in local time. The file's organisers are read
/// only by <c>create</c>; roles are the console's after that.
/// </para>
/// </remarks>
internal sealed class TenantUpdater(NpgsqlDataSource dataSource)
{
    public const string UpdatedAction = "tenant.updated";

    /// <summary>Rows that go with a place: its own names, and what the nightly rollup computes again.</summary>
    private static readonly string[] GoesWithAPlace = ["platform.neighbourhood_name", "landscape.supply_metric", "landscape.opportunity_desert"];

    public async Task<TenantUpdate> UpdateAsync(TenantFile file, bool write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        List<string> problems = [.. TenantFileRules.Problems(file)];

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await ProvisionDatabase.EnsureBypassAsync(connection, ct).ConfigureAwait(false);

        // Outside the transaction, so one PostGIS can't read doesn't stop the rest being checked.
        foreach (TenantArea area in file.Areas.Where(a => a.Boundary is { ValueKind: JsonValueKind.Object }))
        {
            if (await BoundaryProblemAsync(connection, area.Boundary!.Value, ct).ConfigureAwait(false) is { } problem)
            {
                problems.Add($"areas[\"{area.Code}\"]: boundary {problem}");
            }
        }

        await using NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        ProvisionTenant? tenant = await ProvisionDatabase.FindAsync(connection, tx, file.Slug, forUpdate: true, ct).ConfigureAwait(false);
        if (tenant is null)
        {
            problems.Add($"slug \"{file.Slug}\" isn't a tenant. A new one is made with create.");
            throw new ProvisionRefusedException(problems);
        }

        Guid t = tenant.Id.Value;
        if (tenant.Status == "archived")
        {
            problems.Add($"{tenant.Slug} is archived; it isn't changed.");
        }

        if (!string.Equals(tenant.TimeZone, file.Timezone, StringComparison.Ordinal) && tenant.Status != "provisioning")
        {
            problems.Add($"timezone: {tenant.Slug} is {tenant.Status}, and its time zone is {tenant.TimeZone}. It changes only before the tenant opens: bookings, sessions and nightly jobs are in local time.");
        }

        await using (NpgsqlCommand hosts = new(
            "select host::text from platform.tenant_domain where host = any($1::citext[]) and tenant_id <> $2 order by 1", connection, tx))
        {
            hosts.Parameters.Add(new NpgsqlParameter { Value = file.Domains.ToArray() });
            hosts.Parameters.Add(new NpgsqlParameter { Value = t });
            await using NpgsqlDataReader reader = await hosts.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                problems.Add($"domains: \"{reader.GetString(0)}\" is another tenant's.");
            }
        }

        if (problems.Count > 0)
        {
            throw new ProvisionRefusedException(problems);
        }

        Snapshot before = await SnapshotAsync(connection, tx, t, ct).ConfigureAwait(false);
        List<string> notes = [];
        try
        {
            await WriteAsync(connection, tx, t, file, before, notes, problems, ct).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Two names swapped in one file, say: the database keeps them unique at every step.
            throw new ProvisionRefusedException([.. problems, $"Two things would share a name or code along the way ({ex.ConstraintName}: {ex.Detail}). Nothing was written; make the change in two updates."]);
        }

        if (problems.Count > 0)
        {
            throw new ProvisionRefusedException(problems);
        }

        Snapshot after = await SnapshotAsync(connection, tx, t, ct).ConfigureAwait(false);
        List<string> changes = Diff(before, after);
        bool written = write && changes.Count > 0;
        if (written)
        {
            await ProvisionDatabase.AuditAsync(connection, tx, tenant.Id, UpdatedAction, new Dictionary<string, object>
            {
                ["slug"] = tenant.Slug,
                ["changes"] = changes.Count,
            }, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
        }

        return new TenantUpdate(tenant.Id, tenant.Slug, changes, notes, written);
    }

    private static async Task WriteAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid t, TenantFile file, Snapshot before,
        List<string> notes, List<string> problems, CancellationToken ct)
    {
        await RunAsync(connection, tx,
            [Row("""
                 update platform.tenant
                    set display_name = $2, region_name = $3, region_kind = $4, default_locale = $5, timezone = $6,
                        student_privacy_pack = $7, min_cell_size = $8, privacy_contact_email = $9, data_location = $10,
                        distance_unit = $11
                  where id = $1
                    and (display_name, region_name, region_kind, default_locale, timezone, student_privacy_pack, min_cell_size,
                         privacy_contact_email, data_location, distance_unit)
                        is distinct from ($2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
                 """, t, file.DisplayName.Trim(), file.RegionName.Trim(), file.RegionKind, file.DefaultLocale, file.Timezone,
                file.StudentPrivacyPack, file.MinCellSize, file.PrivacyContactEmail!.Trim(), file.DataLocation!.Trim(), file.DistanceUnit)], ct).ConfigureAwait(false);

        await WriteLanguagesAsync(connection, tx, t, file, before, notes, ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [
                Row("delete from platform.tenant_domain where tenant_id = $1 and host <> all($2::citext[])", t, file.Domains.ToArray()),
                Row("update platform.tenant_domain set is_primary = false where tenant_id = $1 and is_primary and host <> $2::citext", t, file.Domains[0]),
                .. file.Domains.Select((host, i) => Row(
                    """
                    insert into platform.tenant_domain (tenant_id, host, is_primary) values ($1, $2, $3)
                    on conflict (host) do update set is_primary = excluded.is_primary where platform.tenant_domain.tenant_id = excluded.tenant_id
                    """, t, host, i == 0)),
            ], ct).ConfigureAwait(false);

        // Places: the ones in the file written as it has them, parents first.
        Dictionary<string, Guid> areaIds = file.Areas.ToDictionary(
            a => a.Code, a => before.Areas.TryGetValue(a.Code, out AreaRow? had) ? had.Id : UuidV7.NewId(), StringComparer.OrdinalIgnoreCase);
        Guid[] leavingAreas = [.. before.Areas.Values.Where(a => !areaIds.ContainsKey(a.Code)).Select(a => a.Id)];
        Dictionary<string, TenantArea> byCode = file.Areas.ToDictionary(a => a.Code, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> depth = file.Areas.ToDictionary(a => a.Code, a => Depth(a), StringComparer.OrdinalIgnoreCase);

        await RunAsync(connection, tx,
            [.. file.Areas.OrderBy(a => depth[a.Code]).Select(a => Row(
                """
                insert into platform.neighbourhood (id, tenant_id, parent_id, code, kind, boundary, source)
                values ($1, $2, $3::uuid, $4, $5, st_multi(st_setsrid(st_geomfromgeojson($6::text), 4326))::geography, 'tenant-file')
                on conflict (id) do update
                   set parent_id = excluded.parent_id, code = excluded.code, kind = excluded.kind, boundary = excluded.boundary,
                       effective_to = null, updated_at = now()
                """, areaIds[a.Code], t, a.Parent is { } p ? areaIds[p] : null, a.Code, a.Kind, a.Boundary?.GetRawText()))], ct).ConfigureAwait(false);

        await RunAsync(connection, tx,
            [
                Row("delete from platform.neighbourhood_name where neighbourhood_id = any($1)", areaIds.Values.ToArray()),
                .. file.Areas.SelectMany(a => a.Name.Select(n => Row(
                    "insert into platform.neighbourhood_name (neighbourhood_id, locale, name) values ($1, $2, $3)", areaIds[a.Code], n.Key, n.Value.Trim()))),
            ], ct).ConfigureAwait(false);

        // A place without a boundary of its own is the union of its children's, as create makes
        // it, from the deepest up; a place on its way out counts for nothing.
        foreach (IGrouping<int, TenantArea> level in file.Areas.Where(a => a.Boundary is null)
                     .GroupBy(a => depth[a.Code]).OrderByDescending(g => g.Key))
        {
            await RunAsync(connection, tx,
                [Row("""
                     update platform.neighbourhood m
                        set boundary = u.shape::geography
                       from (select parent_id, st_multi(st_collectionextract(st_union(boundary::geometry), 3)) as shape
                               from platform.neighbourhood
                              where tenant_id = $1 and boundary is not null and id <> all($3)
                              group by parent_id) u
                      where m.id = u.parent_id and m.boundary is null and m.id = any($2)
                     """, t, level.Select(a => areaIds[a.Code]).ToArray(), leavingAreas)], ct).ConfigureAwait(false);
        }

        await RunAsync(connection, tx,
            [Row("""
                 update platform.neighbourhood
                    set centroid = case when boundary is null then null else st_centroid(boundary::geometry)::geography end,
                        land_area_sqkm = case when boundary is null then null else round((st_area(boundary) / 1e6)::numeric, 3) end
                  where tenant_id = $1
                 """, t)], ct).ConfigureAwait(false);

        // Districts, then schools, each matched to what's there by NCES id, else by name.
        Guid[] districtIds = Match(
            [.. file.Districts.Select(d => (d.Name.Trim(), d.NcesId))], [.. before.Districts.Values.Select(d => (d.Id, d.Name, d.NcesId))]);
        Dictionary<string, Guid> districtByName = file.Districts.Select((d, i) => (d.Name, Id: districtIds[i]))
            .ToDictionary(d => d.Name, d => d.Id, StringComparer.Ordinal);
        await RunAsync(connection, tx,
            [.. file.Districts.Select((d, i) => Row(
                """
                insert into platform.school_district (id, tenant_id, name, nces_lea_id) values ($1, $2, $3, $4::text)
                on conflict (id) do update set name = excluded.name, nces_lea_id = excluded.nces_lea_id
                """, districtIds[i], t, d.Name.Trim(), d.NcesId)),
             .. file.Districts.Select((d, i) => Row(
                 """
                 update platform.school_district
                    set boundary = (select st_multi(st_collectionextract(st_union(boundary::geometry), 3))::geography
                                      from platform.neighbourhood where id = any($2))
                  where id = $1
                 """, districtIds[i], d.Areas.Select(c => areaIds[c]).ToArray()))], ct).ConfigureAwait(false);

        Guid[] schoolIds = Match(
            [.. file.Schools.Select(s => (s.Name.Trim(), s.NcesId))], [.. before.Schools.Values.Select(s => (s.Id, s.Name, s.NcesId))]);
        await RunAsync(connection, tx,
            [.. file.Schools.Select((s, i) => Row(
                """
                insert into platform.school (id, tenant_id, district_id, name, nces_school_id, grade_min, grade_max, location, neighbourhood_id, is_active)
                select $1, $2, $3::uuid, $4, $5::text, $6::smallint, $7::smallint, p.point,
                       coalesce($10::uuid, (select n.id from platform.neighbourhood n
                                       where n.tenant_id = $2 and n.kind = 'neighbourhood' and n.id <> all($11) and st_covers(n.boundary, p.point)
                                       order by n.land_area_sqkm, n.code limit 1)), true
                  from (select st_setsrid(st_makepoint($8, $9), 4326)::geography as point) p
                on conflict (id) do update
                   set district_id = excluded.district_id, name = excluded.name, nces_school_id = excluded.nces_school_id,
                       grade_min = excluded.grade_min, grade_max = excluded.grade_max, location = excluded.location,
                       neighbourhood_id = excluded.neighbourhood_id, is_active = true
                """, schoolIds[i], t, s.District is { } d ? districtByName[d] : null, s.Name.Trim(), s.NcesId, s.GradeMin, s.GradeMax,
                s.Location[0], s.Location[1], s.Area is { } a ? areaIds[a] : null, leavingAreas))], ct).ConfigureAwait(false);

        // What's left out: schools, then districts, then places, since each refers to the next.
        Guid[] leavingSchools = [.. before.Schools.Keys.Except(schoolIds)];
        (Guid[] goneSchools, Dictionary<Guid, string> keptSchools) = await LeaveAsync(connection, tx, "platform.school", leavingSchools, ct).ConfigureAwait(false);
        await RunAsync(connection, tx,
            [
                Row("delete from platform.school where id = any($1)", goneSchools),
                Row("update platform.school set is_active = false where id = any($1)", keptSchools.Keys.ToArray()),
            ], ct).ConfigureAwait(false);
        notes.AddRange(keptSchools.Select(k => $"schools[\"{before.Schools[k.Key].Name}\"]: retired, not removed: {k.Value} refer to it."));

        Guid[] leavingDistricts = [.. before.Districts.Keys.Except(districtIds)];
        (Guid[] goneDistricts, Dictionary<Guid, string> keptDistricts) = await LeaveAsync(connection, tx, "platform.school_district", leavingDistricts, ct).ConfigureAwait(false);
        problems.AddRange(keptDistricts.Select(k =>
            $"districts[\"{before.Districts[k.Key].Name}\"]: isn't in the file, but {k.Value} refer to it, and a district can't be retired. Keep it in the file, or move those first."));
        await RunAsync(connection, tx, [Row("delete from platform.school_district where id = any($1)", goneDistricts)], ct).ConfigureAwait(false);

        (Guid[] goneAreas, Dictionary<Guid, string> keptAreas) = await LeaveAsync(connection, tx, "platform.neighbourhood", leavingAreas, ct).ConfigureAwait(false);
        await RunAsync(connection, tx,
            [
                Row("delete from platform.neighbourhood where id = any($1)", goneAreas),
                Row("""
                    update platform.neighbourhood
                       set effective_to = current_date - 1,
                           effective_from = case when effective_from >= current_date - 1 then null else effective_from end,
                           updated_at = now()
                     where id = any($1) and (effective_to is null or effective_to >= current_date)
                    """, keptAreas.Keys.ToArray()),
            ], ct).ConfigureAwait(false);
        Dictionary<Guid, string> areaCodes = before.Areas.Values.ToDictionary(a => a.Id, a => a.Code);
        notes.AddRange(keptAreas.Select(k => $"areas[\"{areaCodes[k.Key]}\"]: retired, not removed: {k.Value} refer to it."));

        await using NpgsqlCommand unplaced = new(
            "select name from platform.school where tenant_id = $1 and is_active and neighbourhood_id is null order by name", connection, tx);
        unplaced.Parameters.Add(new NpgsqlParameter { Value = t });
        await using NpgsqlDataReader reader = await unplaced.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            notes.Add($"schools[\"{reader.GetString(0)}\"]: no neighbourhood covers it, so it isn't found by neighbourhood.");
        }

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

    /// <summary>
    /// The languages offered, in the file's order. A language added gets the standard taxonomy's
    /// names in it, where the county hasn't named a term already; one taken away is said with how
    /// many accounts chose it.
    /// </summary>
    private static async Task WriteLanguagesAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, Guid t, TenantFile file, Snapshot before, List<string> notes, CancellationToken ct)
    {
        Locale[] locales = [.. file.Locales.Select(code => Locale.TryFromCode(code, out Locale l) ? l : throw new InvalidOperationException(code))];
        string[] removed = [.. before.Locales.Select(l => l.Locale).Except(file.Locales, StringComparer.Ordinal)];
        string[] added = [.. file.Locales.Except(before.Locales.Select(l => l.Locale), StringComparer.Ordinal)];

        if (removed.Length > 0)
        {
            await using NpgsqlCommand chose = new(
                "select locale, count(*) from identity.app_user where tenant_id = $1 and locale = any($2) group by locale order by locale", connection, tx);
            chose.Parameters.Add(new NpgsqlParameter { Value = t });
            chose.Parameters.Add(new NpgsqlParameter { Value = removed });
            await using NpgsqlDataReader reader = await chose.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                notes.Add(string.Create(CultureInfo.InvariantCulture,
                    $"locales: {reader.GetInt64(1)} accounts chose \"{reader.GetString(0)}\", which isn't offered any more."));
            }
        }

        await RunAsync(connection, tx,
            [
                Row("delete from platform.tenant_locale where tenant_id = $1 and locale <> all($2)", t, file.Locales.ToArray()),
                Row("update platform.tenant_locale set is_default = false where tenant_id = $1 and is_default and locale <> $2", t, file.DefaultLocale),
                .. locales.Select((l, i) => Row(
                    """
                    insert into platform.tenant_locale (tenant_id, locale, is_default, is_rtl, ts_config, sort_order)
                    values ($1, $2, $3, $4, $5, $6)
                    on conflict (tenant_id, locale) do update
                       set is_default = excluded.is_default, is_rtl = excluded.is_rtl, ts_config = excluded.ts_config, sort_order = excluded.sort_order
                    """, t, l.Code, l.Code == file.DefaultLocale, l.IsRightToLeft, l.TextSearchConfig, (short)i)),
            ], ct).ConfigureAwait(false);

        IReadOnlyList<SeedTerm> terms = KettleTaxonomy.Terms();
        foreach (string locale in added)
        {
            int named = await RunAsync(connection, tx,
                [.. terms.Where(x => x.Names.ContainsKey(locale)).Select(x => Row(
                    """
                    insert into platform.taxonomy_term_name (term_id, locale, name)
                    select id, $3, $4 from platform.taxonomy_term where tenant_id = $1 and vocabulary = $2 and code = $5
                    on conflict do nothing
                    """, t, x.Vocabulary, locale, x.Names[locale], x.Code))], ct).ConfigureAwait(false);
            if (named > 0)
            {
                notes.Add(string.Create(CultureInfo.InvariantCulture,
                    $"locales: the standard taxonomy's names in \"{locale}\" were added to {named} terms; they need a native speaker's review (Q13)."));
            }
        }
    }

    /// <summary>
    /// Of the rows leaving <paramref name="table"/>, those nothing refers to (to remove) and the
    /// rest, each with what refers to it (to retire, or to refuse). Read from the catalog, so a
    /// table a later release adds is counted too. A row referring only to others that are leaving
    /// doesn't keep them, unless it's kept itself.
    /// </summary>
    private static async Task<(Guid[] Gone, Dictionary<Guid, string> Kept)> LeaveAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, string table, Guid[] leaving, CancellationToken ct)
    {
        Dictionary<Guid, string> kept = [];
        if (leaving.Length == 0)
        {
            return ([], kept);
        }

        List<(string Table, string Column, bool Self)> keys = [];
        await using (NpgsqlCommand fks = new(
            """
            select format('%I.%I', n.nspname, c.relname), quote_ident(a.attname), k.conrelid = k.confrelid
              from pg_constraint k
              join pg_class c on c.oid = k.conrelid
              join pg_namespace n on n.oid = c.relnamespace
              join pg_attribute a on a.attrelid = k.conrelid and a.attnum = k.conkey[1]
             where k.contype = 'f' and k.confrelid = $1::regclass and cardinality(k.conkey) = 1
             order by 1, 2
            """, connection, tx))
        {
            fks.Parameters.Add(new NpgsqlParameter { Value = table });
            await using NpgsqlDataReader reader = await fks.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!GoesWithAPlace.Contains(reader.GetString(0), StringComparer.Ordinal))
                {
                    keys.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
                }
            }
        }

        HashSet<Guid> gone = [.. leaving];
        while (true)
        {
            Dictionary<Guid, List<string>> referred = [];
            foreach ((string from, string column, bool self) in keys)
            {
                await using NpgsqlCommand count = Count(connection, tx, from, column, self);
                count.Parameters.Add(new NpgsqlParameter { Value = gone.ToArray() });
                await using NpgsqlDataReader reader = await count.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    Guid id = reader.GetGuid(0);
                    if (!referred.TryGetValue(id, out List<string>? by))
                    {
                        referred[id] = by = [];
                    }

                    by.Add(string.Create(CultureInfo.InvariantCulture, $"{reader.GetInt64(1)} in {from}"));
                }
            }

            if (referred.Count == 0)
            {
                return ([.. gone], kept);
            }

            foreach ((Guid id, List<string> by) in referred)
            {
                gone.Remove(id);
                kept[id] = string.Join(", ", by);
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The table and column are the catalog's own foreign keys, quoted by format('%I') and quote_ident; the ids are a bound parameter.")]
    private static NpgsqlCommand Count(NpgsqlConnection connection, NpgsqlTransaction tx, string table, string column, bool self) =>
        new(self
                ? $"select {column}, count(*) from {table} where {column} = any($1) and not (id = any($1)) group by 1"
                : $"select {column}, count(*) from {table} where {column} = any($1) group by 1",
            connection, tx);

    /// <summary>For each wanted (name, NCES id), the id of the one already there, or a new one: by NCES id first, then by name.</summary>
    private static Guid[] Match(IReadOnlyList<(string Name, string? Nces)> wanted, IReadOnlyList<(Guid Id, string Name, string? Nces)> existing)
    {
        Guid?[] ids = new Guid?[wanted.Count];
        HashSet<Guid> taken = [];
        for (int i = 0; i < wanted.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(wanted[i].Nces)
                && existing.Where(e => !taken.Contains(e.Id) && string.Equals(e.Nces, wanted[i].Nces, StringComparison.Ordinal)).Select(e => (Guid?)e.Id).FirstOrDefault() is { } hit)
            {
                ids[i] = hit;
                taken.Add(hit);
            }
        }

        for (int i = 0; i < wanted.Count; i++)
        {
            if (ids[i] is null
                && existing.Where(e => !taken.Contains(e.Id) && string.Equals(e.Name, wanted[i].Name, StringComparison.Ordinal)).Select(e => (Guid?)e.Id).FirstOrDefault() is { } hit)
            {
                ids[i] = hit;
                taken.Add(hit);
            }
        }

        return [.. ids.Select(id => id ?? UuidV7.NewId())];
    }

    // ---- before and after ----------------------------------------------------------------

    private sealed record Snapshot(
        IReadOnlyList<(string Name, string? Value)> Settings,
        IReadOnlyList<(string Host, bool Primary)> Domains,
        IReadOnlyList<(string Locale, bool Default)> Locales,
        IReadOnlyDictionary<string, AreaRow> Areas,
        IReadOnlyDictionary<Guid, DistrictRow> Districts,
        IReadOnlyDictionary<Guid, SchoolRow> Schools);

    private sealed record AreaRow(Guid Id, string Code, string Kind, string? Parent, string Boundary, bool Retired, IReadOnlyDictionary<string, string> Names);

    private sealed record DistrictRow(Guid Id, string Name, string? NcesId, string Boundary);

    private sealed record SchoolRow(Guid Id, string Name, string? NcesId, string? District, string Grades, string? Location, string? Area, bool Active);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Each query is a constant in this method; the tenant is a bound parameter.")]
    private static async Task<Snapshot> SnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid t, CancellationToken ct)
    {
        string[] settingNames = ["displayName", "regionName", "regionKind", "defaultLocale", "timezone", "studentPrivacyPack", "minCellSize", "privacyContactEmail", "dataLocation", "distanceUnit"];
        List<(string, string?)> settings = [];
        await ReadAsync(
            """
            select display_name, region_name, region_kind, default_locale, timezone, student_privacy_pack, min_cell_size::text,
                   privacy_contact_email, data_location, distance_unit
              from platform.tenant where id = $1
            """,
            r => settings.AddRange(settingNames.Select((name, i) => (name, r.IsDBNull(i) ? null : r.GetString(i)))));

        List<(string, bool)> domains = [];
        await ReadAsync("select host::text, is_primary from platform.tenant_domain where tenant_id = $1 order by is_primary desc, host",
            r => domains.Add((r.GetString(0), r.GetBoolean(1))));

        List<(string, bool)> locales = [];
        await ReadAsync("select locale, is_default from platform.tenant_locale where tenant_id = $1 order by sort_order, locale",
            r => locales.Add((r.GetString(0), r.GetBoolean(1))));

        Dictionary<string, AreaRow> areas = new(StringComparer.OrdinalIgnoreCase);
        await ReadAsync(
            """
            select n.id, n.code::text, n.kind, p.code::text, coalesce(md5(st_asbinary(n.boundary)), ''),
                   n.effective_to is not null and n.effective_to < current_date,
                   coalesce((select jsonb_object_agg(nm.locale, nm.name) from platform.neighbourhood_name nm where nm.neighbourhood_id = n.id), '{}')::text
              from platform.neighbourhood n left join platform.neighbourhood p on p.id = n.parent_id
             where n.tenant_id = $1
            """,
            r => areas[r.GetString(1)] = new AreaRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetString(4), r.GetBoolean(5), JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(6))!));

        Dictionary<Guid, DistrictRow> districts = [];
        await ReadAsync("select id, name, nces_lea_id, coalesce(md5(st_asbinary(boundary)), '') from platform.school_district where tenant_id = $1",
            r => districts[r.GetGuid(0)] = new DistrictRow(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3)));

        Dictionary<Guid, SchoolRow> schools = [];
        await ReadAsync(
            """
            select s.id, s.name, s.nces_school_id, d.name, concat_ws(' to ', coalesce(s.grade_min::text, '?'), coalesce(s.grade_max::text, '?')),
                   st_astext(s.location::geometry), n.code::text, s.is_active
              from platform.school s
              left join platform.school_district d on d.id = s.district_id
              left join platform.neighbourhood n on n.id = s.neighbourhood_id
             where s.tenant_id = $1
            """,
            r => schools[r.GetGuid(0)] = new SchoolRow(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetBoolean(7)));

        return new Snapshot(settings, domains, locales, areas, districts, schools);

        async Task ReadAsync(string sql, Action<NpgsqlDataReader> row)
        {
            await using NpgsqlCommand command = new(sql, connection, tx);
            command.Parameters.Add(new NpgsqlParameter { Value = t });
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                row(reader);
            }
        }
    }

    /// <summary>Every difference, in the tenant file's own words.</summary>
    private static List<string> Diff(Snapshot a, Snapshot b)
    {
        List<string> changes = [];
        foreach (((string name, string? was), (_, string? now)) in a.Settings.Zip(b.Settings))
        {
            if (!string.Equals(was, now, StringComparison.Ordinal))
            {
                changes.Add($"{name} is now \"{now}\" (was \"{was}\").");
            }
        }

        Set("domains", [.. a.Domains.Select(d => d.Host)], [.. b.Domains.Select(d => d.Host)]);
        string? wasPrimary = a.Domains.Where(d => d.Primary).Select(d => d.Host).FirstOrDefault();
        string? nowPrimary = b.Domains.Where(d => d.Primary).Select(d => d.Host).FirstOrDefault();
        if (!string.Equals(wasPrimary, nowPrimary, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add($"domains: the primary is now \"{nowPrimary}\" (was \"{wasPrimary}\").");
        }

        string[] wasLocales = [.. a.Locales.Select(l => l.Locale)];
        string[] nowLocales = [.. b.Locales.Select(l => l.Locale)];
        Set("locales", wasLocales, nowLocales);
        if (wasLocales.Order(StringComparer.Ordinal).SequenceEqual(nowLocales.Order(StringComparer.Ordinal)) && !wasLocales.SequenceEqual(nowLocales))
        {
            changes.Add($"locales: now in the order {string.Join(", ", nowLocales)}.");
        }

        foreach (string code in a.Areas.Keys.Union(b.Areas.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            string at = $"areas[\"{code}\"]";
            if (!a.Areas.TryGetValue(code, out AreaRow? was))
            {
                changes.Add($"{at}: added.");
                continue;
            }

            if (!b.Areas.TryGetValue(code, out AreaRow? now))
            {
                changes.Add($"{at}: removed.");
                continue;
            }

            if (was.Retired != now.Retired)
            {
                changes.Add(now.Retired ? $"{at}: retired." : $"{at}: brought back.");
            }

            Value(at, "kind", was.Kind, now.Kind);
            Value(at, "parent", was.Parent, now.Parent);
            foreach (string locale in was.Names.Keys.Union(now.Names.Keys).Order(StringComparer.Ordinal))
            {
                Value(at, $"name in {locale}", was.Names.GetValueOrDefault(locale), now.Names.GetValueOrDefault(locale));
            }

            if (was.Boundary != now.Boundary)
            {
                changes.Add($"{at}: boundary changed.");
            }
        }

        foreach (Guid id in a.Districts.Keys.Union(b.Districts.Keys))
        {
            if (!a.Districts.TryGetValue(id, out DistrictRow? was))
            {
                changes.Add($"districts[\"{b.Districts[id].Name}\"]: added.");
                continue;
            }

            if (!b.Districts.TryGetValue(id, out DistrictRow? now))
            {
                changes.Add($"districts[\"{was.Name}\"]: removed.");
                continue;
            }

            string at = $"districts[\"{now.Name}\"]";
            Value(at, "name", was.Name, now.Name);
            Value(at, "NCES id", was.NcesId, now.NcesId);
            if (was.Boundary != now.Boundary)
            {
                changes.Add($"{at}: boundary changed.");
            }
        }

        foreach (Guid id in a.Schools.Keys.Union(b.Schools.Keys))
        {
            if (!a.Schools.TryGetValue(id, out SchoolRow? was))
            {
                changes.Add($"schools[\"{b.Schools[id].Name}\"]: added.");
                continue;
            }

            if (!b.Schools.TryGetValue(id, out SchoolRow? now))
            {
                changes.Add($"schools[\"{was.Name}\"]: removed.");
                continue;
            }

            string at = $"schools[\"{now.Name}\"]";
            if (was.Active != now.Active)
            {
                changes.Add(now.Active ? $"{at}: brought back." : $"{at}: retired.");
            }

            Value(at, "name", was.Name, now.Name);
            Value(at, "NCES id", was.NcesId, now.NcesId);
            Value(at, "district", was.District, now.District);
            Value(at, "grades", was.Grades, now.Grades);
            Value(at, "location", was.Location, now.Location);
            Value(at, "neighbourhood", was.Area, now.Area);
        }

        return changes;

        void Value(string at, string what, string? was, string? now)
        {
            if (!string.Equals(was, now, StringComparison.Ordinal))
            {
                changes.Add(was is null ? $"{at}: {what} \"{now}\" added."
                    : now is null ? $"{at}: {what} \"{was}\" removed."
                    : $"{at}: {what} is now \"{now}\" (was \"{was}\").");
            }
        }

        void Set(string what, string[] was, string[] now)
        {
            changes.AddRange(now.Except(was, StringComparer.OrdinalIgnoreCase).Select(x => $"{what}: \"{x}\" added."));
            changes.AddRange(was.Except(now, StringComparer.OrdinalIgnoreCase).Select(x => $"{what}: \"{x}\" removed."));
        }
    }
}

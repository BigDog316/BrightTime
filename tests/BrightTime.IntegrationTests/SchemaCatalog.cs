using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// A database's schema as lines of text, one per object, for comparing two databases (D171).
/// </summary>
/// <remarks>
/// <para>
/// It covers what <c>db/schema</c> makes: schemas, tables, partitions, views, sequences and
/// composite types; columns, with type, nullability, default, identity, generation, collation
/// and grants; constraints, including PostgreSQL 18's named not-null ones; indexes; functions,
/// whole; triggers; row-level security, forced or not, and every policy; enums, domains and
/// ranges; text-search configurations and dictionaries; extended statistics; rules; default
/// privileges; event triggers; extensions; owners, grants and comments throughout; and every
/// table's rows, hashed.
/// </para>
/// <para>
/// Left out on purpose: column order (a migration can only add a column at the end), the
/// migrator's own journal, objects that belong to an extension, and roles, which belong to
/// the cluster rather than the database. Line endings in function bodies are made LF, since a
/// Windows checkout can hold either.
/// </para>
/// </remarks>
internal static class SchemaCatalog
{
    private const string Query = """
        with ns as (
          select oid, nspname from pg_namespace
          where nspname not in ('pg_catalog', 'information_schema', 'pg_toast', 'brighttime_migration')
            and nspname not like 'pg_temp_%' and nspname not like 'pg_toast_temp_%'
            and not exists (select 1 from pg_depend d where d.classid = 'pg_namespace'::regclass and d.objid = pg_namespace.oid and d.deptype = 'e')
        ),
        rel as (
          select c.*, n.nspname, n.nspname || '.' || c.relname as qname
          from pg_class c join ns n on n.oid = c.relnamespace
          where not exists (select 1 from pg_depend d where d.classid = 'pg_class'::regclass and d.objid = c.oid and d.deptype = 'e')
        ),
        fn as (
          select p.*, n.nspname || '.' || p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ')' as qname
          from pg_proc p join ns n on n.oid = p.pronamespace
          where not exists (select 1 from pg_depend d where d.classid = 'pg_proc'::regclass and d.objid = p.oid and d.deptype = 'e')
        ),
        typ as (
          select t.*, n.nspname || '.' || t.typname as qname
          from pg_type t join ns n on n.oid = t.typnamespace
          where not exists (select 1 from pg_depend d where d.classid = 'pg_type'::regclass and d.objid = t.oid and d.deptype = 'e')
        )
        select 'schema', n.nspname::text,
               concat_ws(' | ', 'owner ' || pg_get_userbyid(s.nspowner),
                         'acl ' || (select string_agg(a::text, ',' order by a::text) from unnest(s.nspacl) a),
                         'comment ' || obj_description(s.oid, 'pg_namespace'))
        from ns n join pg_namespace s on s.oid = n.oid

        union all
        select 'relation', r.qname,
               concat_ws(' | ', 'kind ' || r.relkind::text, 'persistence ' || r.relpersistence::text, 'owner ' || pg_get_userbyid(r.relowner),
                         'acl ' || (select string_agg(a::text, ',' order by a::text) from unnest(r.relacl) a),
                         'rls ' || r.relrowsecurity, 'force ' || r.relforcerowsecurity, 'replica ' || r.relreplident::text,
                         'options ' || array_to_string(r.reloptions, ','),
                         'partition key ' || case when r.relkind = 'p' then pg_get_partkeydef(r.oid) end,
                         'bound ' || pg_get_expr(r.relpartbound, r.oid),
                         'parent ' || (select i.inhparent::regclass::text from pg_inherits i where i.inhrelid = r.oid),
                         'view ' || case when r.relkind in ('v', 'm') then pg_get_viewdef(r.oid, true) end,
                         'comment ' || obj_description(r.oid, 'pg_class'))
        from rel r where r.relkind in ('r', 'p', 'v', 'm', 'f', 'c')

        union all
        select 'sequence', r.qname,
               concat_ws(' | ', 'owner ' || pg_get_userbyid(r.relowner),
                         'acl ' || (select string_agg(a::text, ',' order by a::text) from unnest(r.relacl) a),
                         format('%s start %s by %s min %s max %s cache %s cycle %s', s.seqtypid::regtype, s.seqstart, s.seqincrement,
                                s.seqmin, s.seqmax, s.seqcache, s.seqcycle),
                         'owned by ' || (select d.refobjid::regclass::text || '.' || a.attname from pg_depend d
                                         join pg_attribute a on a.attrelid = d.refobjid and a.attnum = d.refobjsubid
                                         where d.classid = 'pg_class'::regclass and d.objid = r.oid and d.deptype in ('a', 'i')
                                           and d.refclassid = 'pg_class'::regclass))
        from rel r join pg_sequence s on s.seqrelid = r.oid

        union all
        select 'column', r.qname || '.' || a.attname,
               concat_ws(' | ', 'type ' || format_type(a.atttypid, a.atttypmod), 'not null ' || a.attnotnull,
                         'default ' || pg_get_expr(d.adbin, d.adrelid), 'identity ' || nullif(a.attidentity::text, ''),
                         'generated ' || nullif(a.attgenerated::text, ''),
                         'collation ' || case when a.attcollation <> t.typcollation then a.attcollation::regcollation::text end,
                         'storage ' || case when a.attstorage <> t.typstorage then a.attstorage::text end,
                         'acl ' || (select string_agg(x::text, ',' order by x::text) from unnest(a.attacl) x),
                         'comment ' || col_description(r.oid, a.attnum))
        from rel r
        join pg_attribute a on a.attrelid = r.oid and a.attnum > 0 and not a.attisdropped
        join pg_type t on t.oid = a.atttypid
        left join pg_attrdef d on d.adrelid = a.attrelid and d.adnum = a.attnum
        where r.relkind in ('r', 'p', 'v', 'm', 'f', 'c')

        union all
        select 'constraint', coalesce(r.qname, ty.qname) || '.' || co.conname,
               concat_ws(' | ', pg_get_constraintdef(co.oid), 'deferrable ' || co.condeferrable, 'deferred ' || co.condeferred,
                         'valid ' || co.convalidated, 'enforced ' || co.conenforced, 'comment ' || obj_description(co.oid, 'pg_constraint'))
        from pg_constraint co
        left join rel r on r.oid = co.conrelid
        left join typ ty on ty.oid = co.contypid
        where (r.oid is not null or ty.oid is not null)
          -- The copies PostgreSQL makes of a parent's constraint, for partitions on either side.
          and co.conparentid = 0

        union all
        select 'index', r.qname,
               concat_ws(' | ', pg_get_indexdef(i.indexrelid), 'valid ' || i.indisvalid, 'clustered ' || i.indisclustered,
                         'replica identity ' || i.indisreplident, 'options ' || array_to_string(r.reloptions, ','),
                         'comment ' || obj_description(r.oid, 'pg_class'))
        from pg_index i join rel r on r.oid = i.indexrelid

        union all
        select 'function', f.qname,
               concat_ws(' | ', replace(pg_get_functiondef(f.oid), E'\r', ''), 'owner ' || pg_get_userbyid(f.proowner),
                         'acl ' || (select string_agg(a::text, ',' order by a::text) from unnest(f.proacl) a),
                         'comment ' || obj_description(f.oid, 'pg_proc'))
        from fn f where f.prokind in ('f', 'p', 'w')

        union all
        select 'aggregate', f.qname, 'owner ' || pg_get_userbyid(f.proowner)
        from fn f where f.prokind = 'a'

        union all
        select 'trigger', r.qname || '.' || tg.tgname,
               concat_ws(' | ', pg_get_triggerdef(tg.oid), 'enabled ' || tg.tgenabled::text, 'comment ' || obj_description(tg.oid, 'pg_trigger'))
        from pg_trigger tg join rel r on r.oid = tg.tgrelid
        where not tg.tgisinternal

        union all
        select 'policy', r.qname || '.' || po.polname,
               concat_ws(' | ', 'command ' || po.polcmd::text, 'permissive ' || po.polpermissive,
                         'roles ' || (select string_agg(rn, ',' order by rn)
                                      from (select case when ro = 0 then 'public' else pg_get_userbyid(ro)::text end as rn
                                            from unnest(po.polroles) ro) pr),
                         'using ' || pg_get_expr(po.polqual, po.polrelid), 'check ' || pg_get_expr(po.polwithcheck, po.polrelid))
        from pg_policy po join rel r on r.oid = po.polrelid

        union all
        select 'type', ty.qname,
               concat_ws(' | ', 'kind ' || ty.typtype::text, 'owner ' || pg_get_userbyid(ty.typowner),
                         'acl ' || (select string_agg(a::text, ',' order by a::text) from unnest(ty.typacl) a),
                         'labels ' || (select string_agg(e.enumlabel, ',' order by e.enumsortorder) from pg_enum e where e.enumtypid = ty.oid),
                         'base ' || case when ty.typtype = 'd' then format_type(ty.typbasetype, ty.typtypmod) end,
                         'not null ' || case when ty.typtype = 'd' then ty.typnotnull::text end,
                         'default ' || ty.typdefault,
                         'range of ' || (select rg.rngsubtype::regtype::text from pg_range rg where rg.rngtypid = ty.oid),
                         'comment ' || obj_description(ty.oid, 'pg_type'))
        from typ ty where ty.typtype in ('e', 'd', 'r')

        union all
        select 'text search configuration', n.nspname || '.' || cfg.cfgname,
               concat_ws(' | ', 'parser ' || (select prs.prsname from pg_ts_parser prs where prs.oid = cfg.cfgparser), 'owner ' || pg_get_userbyid(cfg.cfgowner),
                         'map ' || (select string_agg(m.maptokentype || ':' || m.mapseqno || ':' || m.mapdict::regdictionary::text, ','
                                                      order by m.maptokentype, m.mapseqno)
                                    from pg_ts_config_map m where m.mapcfg = cfg.oid))
        from pg_ts_config cfg join ns n on n.oid = cfg.cfgnamespace

        union all
        select 'text search dictionary', n.nspname || '.' || dct.dictname,
               concat_ws(' | ', 'template ' || (select tm.tmplname from pg_ts_template tm where tm.oid = dct.dicttemplate), 'options ' || dct.dictinitoption,
                         'owner ' || pg_get_userbyid(dct.dictowner))
        from pg_ts_dict dct join ns n on n.oid = dct.dictnamespace

        union all
        select 'statistics', n.nspname || '.' || st.stxname, pg_get_statisticsobjdef(st.oid)
        from pg_statistic_ext st join ns n on n.oid = st.stxnamespace

        union all
        select 'rule', r.qname || '.' || ru.rulename, pg_get_ruledef(ru.oid)
        from pg_rewrite ru join rel r on r.oid = ru.ev_class
        where ru.rulename <> '_RETURN'

        union all
        select 'default privileges', pg_get_userbyid(da.defaclrole) || ' ' || coalesce(da.defaclnamespace::regnamespace::text, '*') || ' ' || da.defaclobjtype::text,
               (select string_agg(a::text, ',' order by a::text) from unnest(da.defaclacl) a)
        from pg_default_acl da

        union all
        select 'event trigger', et.evtname,
               concat_ws(' | ', et.evtevent, et.evtfoid::regproc::text, 'enabled ' || et.evtenabled::text, 'tags ' || array_to_string(et.evttags, ','))
        from pg_event_trigger et

        union all
        select 'extension', e.extname, concat_ws(' | ', 'schema ' || e.extnamespace::regnamespace::text, 'version ' || e.extversion)
        from pg_extension e
        """;

    /// <summary>Every object, keyed by kind and name, with its definition.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Table names the catalog itself returns, quoted by format('%I.%I').")]
    public static async Task<SortedDictionary<string, string>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        SortedDictionary<string, string> objects = new(StringComparer.Ordinal);
        await using (NpgsqlCommand command = new(Query, connection, transaction))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                string key = reader.GetString(0) + " " + reader.GetString(1);
                // A Windows checkout can hold CRLF, and function bodies and comments keep it.
                string definition = await reader.IsDBNullAsync(2, ct) ? string.Empty : reader.GetString(2).Replace("\r", string.Empty, StringComparison.Ordinal);
                objects.Add(key, definition);
            }
        }

        // Every table's rows, so reference data a schema file inserts has to be inserted by a
        // migration too. jsonb orders its keys, so column order doesn't matter.
        List<string> tables = [];
        await using (NpgsqlCommand command = new("""
            select format('%I.%I', n.nspname, c.relname)
            from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where c.relkind = 'r'
              and n.nspname not in ('pg_catalog', 'information_schema', 'pg_toast', 'brighttime_migration')
              and not exists (select 1 from pg_depend d where d.classid = 'pg_class'::regclass and d.objid = c.oid and d.deptype = 'e')
            order by 1
            """, connection, transaction))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (string table in tables)
        {
            await using NpgsqlCommand rows = new(
                $"select count(*) || ' rows ' || coalesce(md5(string_agg(to_jsonb(t)::text, E'\\n' order by to_jsonb(t)::text)), '') from {table} t",
                connection,
                transaction);
            objects.Add("rows " + table, (string)(await rows.ExecuteScalarAsync(ct))!);
        }

        return objects;
    }

    /// <summary>The differences between two snapshots, one line each, empty when they match.</summary>
    public static IReadOnlyList<string> Compare(
        IReadOnlyDictionary<string, string> expected, string expectedLabel, IReadOnlyDictionary<string, string> actual, string actualLabel)
    {
        List<string> differences = [];
        foreach ((string key, string definition) in expected)
        {
            if (!actual.TryGetValue(key, out string? other))
            {
                differences.Add($"only in {expectedLabel}: {key} = {definition}");
            }
            else if (!string.Equals(definition, other, StringComparison.Ordinal))
            {
                differences.Add($"differs: {key}\n  {expectedLabel}: {definition}\n  {actualLabel}: {other}");
            }
        }

        differences.AddRange(actual.Keys.Where(k => !expected.ContainsKey(k)).Select(k => $"only in {actualLabel}: {k} = {actual[k]}"));
        return differences;
    }
}

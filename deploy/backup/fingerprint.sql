-- Every table's row count and a digest of its rows (D154), one line each, in name order:
--
--   psql -X -q -tA -F '|' -d brighttime -f deploy/backup/fingerprint.sql
--
-- Two databases with the same lines hold the same data. The restore drill compares the source at
-- the target moment with what the restore made of it; after a real restore, compare it with a
-- fingerprint taken before. Run it as a superuser, which row-level security doesn't hide rows
-- from. Rows are digested one by one and the digests sorted, so physical order doesn't matter.
-- The drill's own schema is left out.
\set ON_ERROR_STOP on
select format(
         $q$select %L, count(*), md5(coalesce(string_agg(md5(t::text), '' order by md5(t::text)), '')) from %I.%I t$q$,
         n.nspname || '.' || c.relname, n.nspname, c.relname)
  from pg_class c
  join pg_namespace n on n.oid = c.relnamespace
 where c.relkind in ('r', 'p')
   and not c.relispartition
   and c.relpersistence = 'p'
   and n.nspname not in ('pg_catalog', 'information_schema', 'drill')
   and n.nspname not like 'pg\_%'
 order by n.nspname, c.relname
\gexec

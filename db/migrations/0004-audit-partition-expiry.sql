-- =====================================================================
-- BrightTime :: migration 0004 :: the audit log's months go once past every tenant's period (D182)
--
-- platform.drop_expired_audit_partitions(), which the worker's daily partition upkeep calls, and
-- its grants: the worker only.
-- =====================================================================

-- A month of the audit log goes once it's past every tenant's audit period (D182): the
-- partition is dropped whole, so no row is ever updated or deleted. The longest period wins, and a
-- tenant with no audit period, or one that isn't 'delete', keeps every month. The default
-- partition has no month and is never dropped. Dropping a partition locks the whole log for a
-- moment, so it gives up after a few seconds' wait rather than hold up every write behind it, and
-- tries again the next day. SECURITY DEFINER so it reads every tenant's policy and drops what the
-- owner made; it returns the partitions it dropped. Only the worker may call it.
create or replace function platform.drop_expired_audit_partitions()
  returns setof text language plpgsql
  security definer set search_path = pg_catalog, platform set lock_timeout = '5s' as $fn$
declare
  v_days   int;
  v_cutoff timestamptz;
  r        record;
begin
  if not exists (select 1 from platform.tenant)
     or exists (select 1 from platform.tenant t
                 where not exists (select 1 from platform.retention_policy p
                                    where p.tenant_id = t.id and p.data_class = 'audit' and p.action = 'delete')) then
    return;
  end if;
  select max(retain_days) into v_days from platform.retention_policy where data_class = 'audit';
  v_cutoff := now() - make_interval(days => v_days);
  for r in
    select c.relname as name,
           (regexp_match(pg_get_expr(c.relpartbound, c.oid), 'TO \(''([^'']+)''\)'))[1]::timestamptz as upto
      from pg_inherits i join pg_class c on c.oid = i.inhrelid
     where i.inhparent = 'platform.audit_event'::regclass
       and pg_get_expr(c.relpartbound, c.oid) <> 'DEFAULT'
     order by 2
  loop
    exit when r.upto is null or r.upto > v_cutoff;
    execute format('drop table platform.%I', r.name);
    return next r.name;
  end loop;
end
$fn$;

revoke execute on function platform.drop_expired_audit_partitions() from public, brighttime_app;
grant execute on function platform.drop_expired_audit_partitions() to brighttime_jobs;

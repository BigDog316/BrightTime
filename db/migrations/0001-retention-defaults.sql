-- =====================================================================
-- BrightTime :: migration 0001 :: retention defaults (D176)
--
-- Every tenant gets Q4's retention periods in platform.retention_policy: a trigger writes them
-- for each tenant made from now on, and the insert at the end writes them for the tenants there
-- already. A period a county has set already is kept.
-- =====================================================================

-- Q4's defaults (D176): every tenant starts with these, however it's made, and changes them as its
-- own. A data class with no row is kept until the county sets a period: learner portfolios (the
-- young person's own, deleted on request) and field observations (public-asset data) have none.
create or replace function platform.retention_defaults()
returns table (data_class text, retain_days int, legal_basis text)
language sql immutable set search_path = pg_catalog as $fn$
  values ('attendance',            1096, 'Federal grant records, 2 CFR 200.334: 3 years (Q4)'),
         ('application',           1096, 'Funder audit: 3 years (Q4)'),
         ('community_post',         731, '2 years (Q4)'),
         ('message',                731, '2 years (Q4)'),
         ('media',                  731, '2 years after the record that owns it (Q4)'),
         ('search_log',              90, '90 days (Q4)'),
         ('audit',                 2557, '7 years (Q4)'),
         ('survey_response',       1827, '5 years (Q4)'),
         ('notification_delivery',   90, 'Bounces and suppression: 90 days (D176)')
$fn$;

create or replace function platform.seed_retention_policy()
returns trigger
language plpgsql security definer set search_path = pg_catalog, platform as $fn$
begin
  insert into platform.retention_policy (tenant_id, data_class, retain_days, legal_basis)
  select new.id, d.data_class, d.retain_days, d.legal_basis from platform.retention_defaults() d
  on conflict do nothing;
  return null;
end
$fn$;

create trigger trg_tenant_retention_defaults
  after insert on platform.tenant
  for each row execute function platform.seed_retention_policy();

-- As db/schema/99-rls-and-grants.sql grants every platform function.
grant execute on function platform.retention_defaults() to brighttime_app, brighttime_jobs;
grant execute on function platform.seed_retention_policy() to brighttime_app, brighttime_jobs;
alter function platform.seed_retention_policy() owner to brighttime_migrator;
grant insert on platform.retention_policy to brighttime_migrator;
revoke execute on function platform.seed_retention_policy() from public;

insert into platform.retention_policy (tenant_id, data_class, retain_days, legal_basis)
select t.id, d.data_class, d.retain_days, d.legal_basis
  from platform.tenant t cross join platform.retention_defaults() d
on conflict do nothing;

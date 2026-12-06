-- =====================================================================
-- BrightTime :: migration 0011 :: forgetting what waited for a daily email (D196)
--
-- A notification waiting in notify.digest_item is deleted by the daily email that takes it
-- (D195). One whose email never went (a job that died, or none to come) is now forgotten by the
-- nightly retention sweep: the 'daily_email_item' class joins the retention policy, a week for
-- every tenant made from now on and every tenant here already.
-- =====================================================================

alter table platform.retention_policy drop constraint ck_retention_data_class;
alter table platform.retention_policy add constraint ck_retention_data_class check (data_class in
    ('search_log','attendance','application','message','community_post','media',
     'audit','learner_portfolio','field_observation','survey_response','notification_delivery','household',
     'daily_email_item'));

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
         ('notification_delivery',   90, 'Bounces and suppression: 90 days (D176)'),
         ('household',             1096, '3 years without use, then 30 days'' notice (D186)'),
         ('daily_email_item',         7, 'Waiting for a daily email that never went: 7 days (D196)')
$fn$;

insert into platform.retention_policy (tenant_id, data_class, retain_days, legal_basis)
select t.id, d.data_class, d.retain_days, d.legal_basis
  from platform.tenant t cross join platform.retention_defaults() d
 where d.data_class = 'daily_email_item'
on conflict do nothing;

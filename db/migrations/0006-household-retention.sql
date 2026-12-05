-- =====================================================================
-- BrightTime :: migration 0006 :: idle households (D186)
--
-- A household nobody has used for three years has its owner's account deleted through D164's
-- deletion, booked by the nightly retention sweep with 30 days' notice. The 'household' class
-- joins the retention policy, with Q4's three years for every tenant made from now on and every
-- tenant here already; identity.subject_request says which deletions the sweep booked and whose
-- sign-in withdraws them.
-- =====================================================================

alter table platform.retention_policy drop constraint ck_retention_data_class;
alter table platform.retention_policy add constraint ck_retention_data_class check (data_class in
    ('search_log','attendance','application','message','community_post','media',
     'audit','learner_portfolio','field_observation','survey_response','notification_delivery','household'));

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
         ('household',             1096, '3 years without use, then 30 days'' notice (D186)')
$fn$;

insert into platform.retention_policy (tenant_id, data_class, retain_days, legal_basis)
select t.id, d.data_class, d.retain_days, d.legal_basis
  from platform.tenant t cross join platform.retention_defaults() d
 where d.data_class = 'household'
on conflict do nothing;

alter table identity.subject_request add column origin text not null default 'person';
alter table identity.subject_request add column watched_user_ids uuid[];
alter table identity.subject_request add constraint ck_subject_request_origin check (origin in ('person','retention')
    and (origin = 'person' or kind = 'delete')
    and (watched_user_ids is null or origin = 'retention'));

-- =====================================================================
-- BrightTime :: 99 :: row-level security and grants
--
-- Run last. Reviewable in one read, which is the point: the whole
-- isolation surface lives in this file.
--
-- THREE LAYERS
--   1. PERMISSIVE tenant policy on every table that has a tenant_id.
--      Predicate is an indexed equality against platform.current_tenant_id().
--   2. PERMISSIVE parent-derived policy on child tables that have no
--      tenant_id of their own (EXISTS against the already-protected parent).
--   3. RESTRICTIVE "requires actor" policy on youth-record tables.
--      RESTRICTIVE matters: multiple PERMISSIVE policies are OR-ed, so a
--      second permissive policy would WEAKEN isolation, not tighten it.
--
-- brighttime_auth is deliberately absent from layer 3's TO list. Login,
-- registration and password reset have to read identity.app_user before any
-- actor exists, so the authentication path gets its own database principal
-- with grants on the Identity stores and nothing else. The alternative --
-- leaving identity.app_user out of layer 3 -- would expose every user row to
-- an unauthenticated request through any other code path.
--
-- FORCE ROW LEVEL SECURITY is set so that brighttime_owner is bound too.
-- Only brighttime_migrator (BYPASSRLS) can cross tenants, and only for
-- backfills.
-- =====================================================================

-- ---------------------------------------------------------------------
-- Layer 1: tenant isolation, applied to every table carrying tenant_id
-- ---------------------------------------------------------------------
do $$
declare
  r record;
begin
  for r in
    select c.relname as tbl, n.nspname as sch
    from pg_class c
    join pg_namespace n on n.oid = c.relnamespace
    join pg_attribute a on a.attrelid = c.oid and a.attname = 'tenant_id' and a.attnum > 0
    where c.relkind in ('r','p')
      and n.nspname in ('platform','identity','directory','opportunity','enrollment',
                        'attendance','learning','community','workforce','landscape',
                        'analytics','notify','integration')
    order by n.nspname, c.relname
  loop
    execute format('alter table %I.%I enable row level security', r.sch, r.tbl);
    execute format('alter table %I.%I force row level security', r.sch, r.tbl);
    execute format($p$
      create policy tenant_isolation on %I.%I
        as permissive for all
        to brighttime_app, brighttime_jobs, brighttime_readonly, brighttime_auth
        using (tenant_id = platform.current_tenant_id())
        with check (tenant_id = platform.current_tenant_id())
    $p$, r.sch, r.tbl);
  end loop;
end
$$;

-- platform.tenant itself: a request may read only its own tenant row.
alter table platform.tenant enable row level security;
alter table platform.tenant force row level security;
create policy tenant_self on platform.tenant
  as permissive for all
  to brighttime_app, brighttime_jobs, brighttime_readonly, brighttime_auth
  using (id = platform.current_tenant_id())
  with check (id = platform.current_tenant_id());

-- Host -> tenant resolution happens before tenant context exists, so this
-- one table is readable without context. It contains no personal data.
alter table platform.tenant_domain enable row level security;
alter table platform.tenant_domain force row level security;
create policy tenant_domain_lookup on platform.tenant_domain
  as permissive for select
  to brighttime_app, brighttime_jobs, brighttime_auth
  using (true);
create policy tenant_domain_write on platform.tenant_domain
  as permissive for all
  to brighttime_app
  using (tenant_id = platform.current_tenant_id())
  with check (tenant_id = platform.current_tenant_id());

-- The job worker serves every tenant, so it must see every job to claim one. This
-- permissive policy is OR-ed with tenant_isolation for brighttime_jobs only; the
-- application role stays tenant-scoped, so a request can enqueue only for its own
-- tenant. The job table holds identifiers, never personal data (see 10-platform.sql).
alter table platform.job enable row level security;
create policy job_worker_claims on platform.job
  as permissive for all
  to brighttime_jobs
  using (true)
  with check (true);

-- The outbox dispatcher serves every tenant as the job worker does, so it must see every
-- tenant's messages to fan them out. Permissive for brighttime_jobs only; the application role
-- stays tenant-scoped and can publish only for its own tenant.
create policy outbox_dispatch on platform.outbox_message
  as permissive for all
  to brighttime_jobs
  using (true)
  with check (true);

-- Queue health for the readiness probe. A probe has no tenant, so under RLS it would see no
-- outbox or job rows and report no lag. This returns counts and ages only, never a row, and
-- runs as the migrator (BYPASSRLS) so it sees every tenant's queue.
create or replace function platform.queue_health()
returns table (outbox_pending bigint, outbox_oldest_seconds double precision,
               jobs_due bigint, jobs_oldest_due_seconds double precision, jobs_dead bigint)
language sql stable security definer set search_path = pg_catalog, platform as $fn$
  select (select count(*) from platform.outbox_message where processed_at is null),
         (select extract(epoch from now() - min(occurred_at))::double precision
            from platform.outbox_message where processed_at is null),
         (select count(*) from platform.job where state = 'ready' and run_after <= now()),
         (select extract(epoch from now() - min(run_after))::double precision
            from platform.job where state = 'ready' and run_after <= now()),
         (select count(*) from platform.job where state = 'dead');
$fn$;
alter function platform.queue_health() owner to brighttime_migrator;
-- The migrator owns these where it applied the schema; where a superuser did, it needs the grant.
grant select on platform.outbox_message, platform.job to brighttime_migrator;
revoke all on function platform.queue_health() from public;
grant execute on function platform.queue_health() to brighttime_app, brighttime_jobs;

-- A portfolio its owner chose to show is read by people who aren't signed in, and participation
-- sits behind the actor guard (D65). This returns only what a shown portfolio shows: the unhidden
-- records of the portfolio with that link name, when its owner set it link_only or public. No
-- account, no enrolment, nothing hidden. It runs as the migrator (BYPASSRLS), and checks the
-- tenant and the visibility itself.
create or replace function learning.public_participation(p_tenant uuid, p_slug text)
returns table (title text, organisation text, started_on date, ended_on date, sessions_attended int, hours numeric)
language sql stable security definer set search_path = pg_catalog, learning as $fn$
  select pr.title_snapshot, pr.org_name_snapshot, pr.started_on, pr.ended_on, pr.sessions_attended, pr.hours
    from learning.learner_profile lp
    join learning.participation_record pr on pr.user_id = lp.user_id and pr.tenant_id = lp.tenant_id
   where lp.tenant_id = p_tenant
     and lp.public_slug::text = lower(p_slug)
     and lp.visibility in ('link_only', 'public')
     and not pr.is_hidden
   order by pr.started_on desc;
$fn$;
alter function learning.public_participation(uuid, text) owner to brighttime_migrator;
grant select on learning.learner_profile, learning.participation_record to brighttime_migrator;
revoke all on function learning.public_participation(uuid, text) from public;
grant execute on function learning.public_participation(uuid, text) to brighttime_app;

-- The skills on a shown portfolio (D69), which sit behind the actor guard as participation does:
-- the term, the level, and whether an organisation endorsed it. Nothing about who, or which
-- enrolment. The same checks as learning.public_participation, as the migrator.
create or replace function learning.public_skills(p_tenant uuid, p_slug text)
returns table (term_id uuid, level smallint, endorsed boolean)
language sql stable security definer set search_path = pg_catalog, learning as $fn$
  select s.term_id, max(s.level), bool_or(s.evidence_kind = 'participation')
    from learning.learner_profile lp
    join learning.learner_skill s on s.user_id = lp.user_id and s.tenant_id = lp.tenant_id
   where lp.tenant_id = p_tenant
     and lp.public_slug::text = lower(p_slug)
     and lp.visibility in ('link_only', 'public')
   group by s.term_id;
$fn$;
alter function learning.public_skills(uuid, text) owner to brighttime_migrator;
grant select on learning.learner_skill to brighttime_migrator;
revoke all on function learning.public_skills(uuid, text) from public;
grant execute on function learning.public_skills(uuid, text) to brighttime_app;

-- The public showcase (D124), read by people who aren't signed in; its items sit behind the actor
-- guard until they're shown. This returns only what's shown: items their author said yes to and
-- nobody has taken down, while the author may still publish to the showcase (a guardian's consent
-- withdrawn, or an account suspended, takes them all off at once) and the work hasn't been removed.
-- What it returns is what the item holds: no account, no enrolment, no legal name. It runs as the
-- migrator (BYPASSRLS), and checks the tenant itself.
create or replace function community.public_showcase(p_tenant uuid, p_before timestamptz, p_limit int)
returns table (id uuid, display_name text, title text, body text, caption text, org_name text, kind text, published_at timestamptz)
language sql stable security definer set search_path = pg_catalog, community as $fn$
  select s.id, s.display_name, s.title, s.body, s.caption, s.org_name,
         case when s.project_id is not null then 'project' else 'submission' end, s.published_at
    from community.showcase_item s
    join identity.youth_capability c on c.user_id = s.author_user_id and c.tenant_id = s.tenant_id
   where s.tenant_id = p_tenant
     and s.published_at is not null
     and s.unpublished_at is null
     and (p_before is null or s.published_at < p_before)
     and c.can_publish_showcase
     and not c.is_under_13
     and (s.project_id is null or exists (
           select 1 from learning.project p where p.id = s.project_id and p.status in ('approved', 'published')))
     and (s.submission_id is null or exists (
           select 1 from community.submission w where w.id = s.submission_id and w.state = 'accepted'))
   order by s.published_at desc, s.id desc
   limit least(greatest(coalesce(p_limit, 24), 1), 100);
$fn$;
alter function community.public_showcase(uuid, timestamptz, int) owner to brighttime_migrator;
grant select on community.showcase_item, community.submission, identity.youth_capability, learning.project to brighttime_migrator;
revoke all on function community.public_showcase(uuid, timestamptz, int) from public;
grant execute on function community.public_showcase(uuid, timestamptz, int) to brighttime_app;

-- A report from someone who isn't signed in (D128), of what anyone can see: an item on the public
-- showcase, or a shown portfolio. Reports sit behind the actor guard, so a visitor files one
-- through this, which checks the target is shown in the tenant now and files the report open, with
-- no reporter. The reason and severity are the application's to check; the constraints hold them
-- too. Returns the organisation it's about (the nil uuid for a portfolio, which is of none), or null
-- when nothing was filed. As the migrator (BYPASSRLS).
create or replace function community.file_public_report(
  p_tenant uuid, p_id uuid, p_kind text, p_target uuid, p_reason text, p_details text, p_severity text)
returns uuid
language plpgsql volatile security definer set search_path = pg_catalog, community as $fn$
declare
  v_org uuid;
begin
  if p_kind = 'showcase_item' then
    select s.org_id into v_org from community.showcase_item s
     where s.id = p_target and s.tenant_id = p_tenant
       and s.published_at is not null and s.unpublished_at is null;
  elsif p_kind = 'portfolio' then
    if exists (select 1 from learning.learner_profile lp
                where lp.user_id = p_target and lp.tenant_id = p_tenant
                  and lp.visibility in ('link_only', 'public')) then
      v_org := '00000000-0000-0000-0000-000000000000';
    end if;
  end if;

  if v_org is null then
    return null;
  end if;

  insert into community.report (id, tenant_id, target_kind, target_id, reporter_user_id, reporter_is_minor,
                                reason_code, details, severity, state)
  values (p_id, p_tenant, p_kind, p_target, null, false, p_reason, p_details, p_severity, 'open');
  return v_org;
end
$fn$;
alter function community.file_public_report(uuid, uuid, text, uuid, text, text, text) owner to brighttime_migrator;
grant select, insert on community.report to brighttime_migrator;
revoke all on function community.file_public_report(uuid, uuid, text, uuid, text, text, text) from public;
grant execute on function community.file_public_report(uuid, uuid, text, uuid, text, text, text) to brighttime_app;

-- A survey response (D140). Responses sit behind the actor guard, and a resident answers without
-- signing in, so every response is written through this, a young person's in the app too: the
-- survey must be open, in its window and for that audience, and the response holds no account,
-- only, for a young person, the keyed hash that stops a second answer. Answers come as a json
-- array of {key, text, number, choices}; barriers as the kinds chosen. The application checks the
-- answers against the survey's questions. Returns 'ok', 'closed' (not open to that audience now)
-- or 'answered' (that hash has answered). As the migrator (BYPASSRLS).
create or replace function landscape.submit_survey_response(
  p_tenant uuid, p_survey uuid, p_id uuid, p_audience text, p_token bytea, p_neighbourhood uuid,
  p_age_band text, p_locale text, p_answers jsonb, p_barriers text[])
returns text
language plpgsql volatile security definer set search_path = pg_catalog, landscape as $fn$
begin
  if not exists (select 1 from landscape.survey s
                  where s.id = p_survey and s.tenant_id = p_tenant and s.status = 'open'
                    and s.target_audience = p_audience
                    and (s.opens_at is null or s.opens_at <= now())
                    and (s.closes_at is null or s.closes_at > now())) then
    return 'closed';
  end if;

  if p_token is not null and exists (select 1 from landscape.survey_response r
                                      where r.survey_id = p_survey and r.respondent_token_hash = p_token) then
    return 'answered';
  end if;

  insert into landscape.survey_response (id, tenant_id, survey_id, respondent_user_id, respondent_token_hash,
                                         neighbourhood_id, age_band, locale, started_at, submitted_at)
  values (p_id, p_tenant, p_survey, null, p_token, p_neighbourhood, p_age_band, p_locale, now(), now());

  insert into landscape.survey_answer (response_id, question_key, value_text, value_number, value_choices)
  select p_id, a.key, a.text, a.number, a.choices
    from jsonb_to_recordset(coalesce(p_answers, '[]'::jsonb)) as a(key text, text text, number numeric, choices text[]);

  insert into landscape.reported_barrier (id, tenant_id, response_id, neighbourhood_id, barrier_kind, age_band, reported_at)
  select gen_random_uuid(), p_tenant, p_id, p_neighbourhood, b, p_age_band, now()
    from unnest(coalesce(p_barriers, '{}'::text[])) as b;
  return 'ok';
exception when unique_violation then
  return 'answered';
end
$fn$;
alter function landscape.submit_survey_response(uuid, uuid, uuid, text, bytea, uuid, text, text, jsonb, text[]) owner to brighttime_migrator;
grant select on landscape.survey to brighttime_migrator;
grant select, insert on landscape.survey_response, landscape.survey_answer, landscape.reported_barrier to brighttime_migrator;
revoke all on function landscape.submit_survey_response(uuid, uuid, uuid, text, bytea, uuid, text, text, jsonb, text[]) from public;
grant execute on function landscape.submit_survey_response(uuid, uuid, uuid, text, bytea, uuid, text, text, jsonb, text[]) to brighttime_app;

-- platform.data_protection_key: the hosts' shared key ring, encrypted at rest,
-- no tenant data. The hosts read and add keys; nothing updates or deletes one.
alter table platform.data_protection_key enable row level security;
create policy data_protection_key_read on platform.data_protection_key
  as permissive for select to brighttime_app using (true);
create policy data_protection_key_add on platform.data_protection_key
  as permissive for insert to brighttime_app with check (true);

-- platform.blind_index_key holds no tenant data and no key material.
alter table platform.blind_index_key enable row level security;
create policy blind_index_key_read on platform.blind_index_key
  as permissive for select to brighttime_app, brighttime_jobs using (true);

-- ---------------------------------------------------------------------
-- Layer 2: child tables with no tenant_id, protected through their parent.
--
-- Denormalising tenant_id into these would make the predicate an indexed
-- equality instead of a semi-join. They are all single-parent lookups on
-- a primary key, read in detail views rather than in search, so the
-- semi-join is acceptable. Revisit with real plans (see
-- docs/plan/03-indexing-and-query-plans.md, "RLS cost").
-- ---------------------------------------------------------------------
do $$
declare
  r record;
begin
  -- (child schema, child table, child fk column, parent schema, parent table, parent key column)
  for r in
    select * from (values
      ('platform',   'neighbourhood_name',      'neighbourhood_id',      'platform',   'neighbourhood',       'id'),
      ('platform',   'taxonomy_term_name',      'term_id',               'platform',   'taxonomy_term',       'id'),
      ('identity',   'app_user_role',           'user_id',               'identity',   'app_user',            'id'),
      ('identity',   'app_user_claim',          'user_id',               'identity',   'app_user',            'id'),
      ('identity',   'app_user_login',          'user_id',               'identity',   'app_user',            'id'),
      ('identity',   'app_user_token',          'user_id',               'identity',   'app_user',            'id'),
      ('identity',   'user_credential',         'user_id',               'identity',   'app_user',            'id'),
      ('identity',   'refresh_token',           'user_id',               'identity',   'app_user',            'id'),
      ('identity',   'app_role_claim',          'role_id',               'identity',   'app_role',            'id'),
      ('directory',  'site_hours',              'site_id',               'directory',  'site',                'id'),
      ('directory',  'site_assignment',         'org_membership_id',     'directory',  'org_membership',      'id'),
      ('opportunity','listing_translation',     'listing_id',            'opportunity','listing',             'id'),
      ('opportunity','listing_term',            'listing_id',            'opportunity','listing',             'id'),
      ('opportunity','listing_site',            'listing_id',            'opportunity','listing',             'id'),
      ('opportunity','listing_language',        'listing_id',            'opportunity','listing',             'id'),
      ('opportunity','listing_accommodation',   'listing_id',            'opportunity','listing',             'id'),
      ('opportunity','listing_media',           'listing_id',            'opportunity','listing',             'id'),
      ('opportunity','listing_deadline',        'listing_id',            'opportunity','listing',             'id'),
      ('opportunity','collection_item',         'collection_id',         'opportunity','collection',          'id'),
      ('opportunity','collection_translation',  'collection_id',         'opportunity','collection',          'id'),
      ('opportunity','neighbourhood_page_block','page_id',               'opportunity','neighbourhood_page',  'id'),
      ('opportunity','user_interest',           'user_id',               'identity',   'app_user',            'id'),
      ('enrollment', 'listing_form',            'listing_id',            'opportunity','listing',             'id'),
      ('enrollment', 'application_answer',      'application_id',        'enrollment', 'application',         'id'),
      ('enrollment', 'listing_waiver',          'listing_id',            'opportunity','listing',             'id'),
      ('enrollment', 'sliding_scale_tier',      'fee_schedule_id',       'enrollment', 'fee_schedule',        'id'),
      ('learning',   'project_media',           'project_id',            'learning',   'project',             'id'),
      ('learning',   'issuer_key',              'issuer_id',             'learning',   'issuer_profile',      'id'),
      ('learning',   'playlist_step',           'playlist_id',           'learning',   'playlist',            'id'),
      ('learning',   'playlist_step_progress',  'playlist_enrollment_id','learning',   'playlist_enrollment', 'id'),
      ('community',  'post_media',              'post_id',               'community',  'post',                'id'),
      ('community',  'message_media',           'message_id',            'community',  'message',             'id'),
      ('community',  'conversation_participant','conversation_id',       'community',  'conversation',        'id'),
      ('community',  'feedback_score',          'feedback_id',           'community',  'feedback',            'id'),
      ('community',  'rubric_criterion',        'rubric_id',             'community',  'rubric',              'id'),
      ('workforce',  'course_unit',             'course_id',             'workforce',  'course',              'id'),
      ('workforce',  'course_unit_progress',    'course_enrollment_id',  'workforce',  'course_enrollment',   'id'),
      ('workforce',  'mentor_availability',     'mentor_user_id',        'workforce',  'mentor_profile',      'user_id'),
      ('workforce',  'curriculum_session',      'curriculum_id',         'workforce',  'curriculum',          'id'),
      ('workforce',  'curriculum_resource',     'curriculum_id',         'workforce',  'curriculum',          'id'),
      ('landscape',  'asset_feature',           'asset_id',              'landscape',  'asset',               'id'),
      ('landscape',  'asset_photo',             'asset_id',              'landscape',  'asset',               'id'),
      ('landscape',  'survey_answer',           'response_id',           'landscape',  'survey_response',     'id'),
      ('integration','import_row_error',        'import_run_id',         'integration','import_run',          'id')
    ) as t(child_schema, child_table, fk_column, parent_schema, parent_table, parent_key)
  loop
    execute format('alter table %I.%I enable row level security', r.child_schema, r.child_table);
    execute format('alter table %I.%I force row level security', r.child_schema, r.child_table);
    execute format($p$
      create policy tenant_isolation_via_parent on %1$I.%2$I
        as permissive for all
        to brighttime_app, brighttime_jobs, brighttime_readonly, brighttime_auth
        using (exists (select 1 from %4$I.%5$I p
                        where p.%6$I = %1$I.%2$I.%3$I
                          and p.tenant_id = platform.current_tenant_id()))
        with check (exists (select 1 from %4$I.%5$I p
                             where p.%6$I = %1$I.%2$I.%3$I
                               and p.tenant_id = platform.current_tenant_id()))
    $p$, r.child_schema, r.child_table, r.fk_column,
         r.parent_schema, r.parent_table, r.parent_key);
  end loop;
end
$$;

-- ---------------------------------------------------------------------
-- Layer 3: RESTRICTIVE guard on youth-record tables.
--
-- An unauthenticated request (no brighttime.actor_id) can read the public
-- finder all day. It can never touch a row in these tables, whatever bug
-- or injection reaches the query builder.
-- ---------------------------------------------------------------------
do $$
declare
  r record;
begin
  for r in
    select * from (values
      ('identity',  'app_user'),
      ('identity',  'guardian_link'),
      ('identity',  'parental_consent'),
      ('identity',  'consent_record'),
      ('identity',  'youth_capability'),
      ('identity',  'restricted_contact'),
      ('identity',  'youth_access_grant'),
      ('identity',  'subject_request'),
      ('enrollment','family_profile'),
      ('enrollment','family_member'),
      ('enrollment','family_member_support_need'),
      ('enrollment','roster_fact'),
      ('enrollment','family_contact'),
      ('enrollment','profile_share'),
      ('enrollment','application'),
      ('enrollment','enrollment'),
      ('enrollment','waiver_signature'),
      ('enrollment','payment_intent'),
      ('attendance','attendance_record'),
      ('attendance','attendance_sync_batch'),
      ('attendance','checkin_token'),
      ('attendance','pruned_enrollment'),
      ('learning',  'participation_record'),
      ('learning',  'learner_goal'),
      ('learning',  'learner_skill'),
      ('learning',  'playlist_enrollment'),
      ('learning',  'portfolio_export'),
      ('community', 'space_member'),
      ('community', 'post'),
      ('community', 'submission'),
      ('community', 'feedback'),
      ('community', 'conversation'),
      ('community', 'message'),
      ('community', 'report'),
      ('community', 'screening_result'),
      ('community', 'person_restriction'),
      ('community', 'showcase_item'),
      ('landscape', 'survey_response'),
      ('landscape', 'field_observation'),
      ('landscape', 'field_assignment'),
      ('notify',    'notification'),
      ('notify',    'delivery'),
      ('notify',    'push_device'),
      ('notify',    'phone_verification'),
      ('notify',    'email_digest'),
      ('notify',    'digest_item'),
      ('analytics', 'youth_pseudonym'),
      ('analytics', 'participation_youth_day'),
      ('integration','security_incident'),
      ('integration','security_incident_district'),
      ('integration','security_incident_notice'),
      ('integration','security_incident_recipient')
    ) as t(sch, tbl)
  loop
    execute format($p$
      create policy requires_authenticated_actor on %I.%I
        as restrictive for all
        to brighttime_app, brighttime_readonly
        using (platform.has_actor())
        with check (platform.has_actor())
    $p$, r.sch, r.tbl);
  end loop;
end
$$;

-- Background jobs act without a human actor, so they are excluded from the
-- restrictive policy above by not being listed in its TO clause. They are
-- still bound by tenant isolation.
--
-- Kiosk check-in is NOT an exception: an enrolled kiosk authenticates as a
-- device principal and the request carries that principal in
-- brighttime.actor_id, so attendance.checkin_token and
-- attendance.attendance_record are reached with an actor like any other
-- write. A kiosk that has been revoked has no principal and therefore no
-- access, which is the intended behaviour.

-- ---------------------------------------------------------------------
-- Grants
-- ---------------------------------------------------------------------
do $$
declare
  s text;
begin
  foreach s in array array['platform','identity','directory','opportunity','enrollment',
                           'attendance','learning','community','workforce','landscape',
                           'analytics','notify','integration']
  loop
    execute format('revoke all on all tables in schema %I from public', s);
    execute format('grant usage on schema %I to brighttime_app, brighttime_jobs', s);
    execute format('grant select, insert, update, delete on all tables in schema %I to brighttime_app', s);
    execute format('grant select, insert, update, delete on all tables in schema %I to brighttime_jobs', s);
    execute format('grant usage, select on all sequences in schema %I to brighttime_app, brighttime_jobs', s);
    execute format('grant execute on all functions in schema %I to brighttime_app, brighttime_jobs', s);
    execute format('alter default privileges for role brighttime_owner in schema %I
                      grant select, insert, update, delete on tables to brighttime_app, brighttime_jobs', s);
    execute format('alter default privileges for role brighttime_owner in schema %I
                      grant usage, select on sequences to brighttime_app, brighttime_jobs', s);
  end loop;
end
$$;

-- Audit partition upkeep runs as the table owner (SECURITY DEFINER), so only the worker may
-- call it; the blanket function grant above would otherwise let the web app create tables.
-- The blanket grants above reached the audit partitions too; take them back. Writes go through
-- platform.audit_event, never a partition by name (see platform.seal_audit_partition).
do $$
declare
  r record;
begin
  for r in
    select c.relname from pg_inherits i
    join pg_class c on c.oid = i.inhrelid
    where i.inhparent = 'platform.audit_event'::regclass
  loop
    perform platform.seal_audit_partition(r.relname);
  end loop;
end
$$;
revoke execute on function platform.seal_audit_partition(text) from public, brighttime_app, brighttime_jobs;

revoke execute on function platform.ensure_audit_partitions(int) from public, brighttime_app;
revoke execute on function platform.audit_default_partition_rows() from public, brighttime_app;
grant execute on function platform.ensure_audit_partitions(int) to brighttime_jobs;
revoke execute on function platform.pseudonymise_audit(uuid) from public, brighttime_app, brighttime_auth, brighttime_readonly, brighttime_finder;
grant execute on function platform.pseudonymise_audit(uuid) to brighttime_jobs;
grant execute on function platform.audit_default_partition_rows() to brighttime_jobs;
revoke execute on function platform.drop_expired_audit_partitions() from public, brighttime_app;
grant execute on function platform.drop_expired_audit_partitions() to brighttime_jobs;
-- A tenant's retention defaults are written whoever makes the tenant (D176), past its RLS.
alter function platform.seed_retention_policy() owner to brighttime_migrator;
-- The migrator owns the table where it applied the schema; where a superuser did, it needs the grant.
grant insert on platform.retention_policy to brighttime_migrator;
revoke execute on function platform.seed_retention_policy() from public;

-- Append-only tables: take the grants away rather than relying on the
-- trigger alone. Two independent controls.
do $$
declare
  r record;
begin
  for r in
    select * from (values
      ('platform',  'audit_event'),
      ('directory', 'organisation_vetting_event'),
      ('opportunity','listing_revision'),
      ('enrollment','waiver_signature'),
      ('community', 'moderation_action')
    ) as t(sch, tbl)
  loop
    execute format('revoke update, delete, truncate on %I.%I from brighttime_app, brighttime_jobs',
                   r.sch, r.tbl);
  end loop;
end
$$;

-- Schema public stays closed to CREATE, which is what the revoke in 00 protects
-- against (functions planted in public). USAGE is granted so the application
-- roles can use what lives there: the pg_trgm % operator and citext comparison.
-- Without it, fuzzy search and case-insensitive email lookups fail for the app.
grant usage on schema public to brighttime_app, brighttime_jobs, brighttime_readonly, brighttime_auth;

-- The key ring is append-only: a key is added, never changed or removed in place.
revoke update, delete, truncate on platform.data_protection_key from brighttime_app, brighttime_jobs;

-- What the re-encryption pass found (D159) is the worker's to write; requests have no use for it.
revoke all on platform.field_key_status from brighttime_app;

-- Authentication role: the Identity stores and the tenant lookup. Nothing
-- else. It has no grant on enrollment, attendance, community, learning or
-- analytics, so even though it is exempt from the actor guard it cannot
-- reach a youth record.
grant usage on schema identity, platform to brighttime_auth;
grant select, insert, update on identity.app_user to brighttime_auth;
grant select on identity.app_role, identity.app_role_claim to brighttime_auth;
grant select, insert, delete on identity.app_user_role to brighttime_auth;
grant select, insert, update, delete on identity.app_user_claim to brighttime_auth;
grant select, insert, delete on identity.app_user_login to brighttime_auth;
grant select, insert, update, delete on identity.app_user_token to brighttime_auth;
grant select, insert, delete on identity.external_link_code to brighttime_auth;
grant select, insert, update on identity.user_credential to brighttime_auth;
grant select, insert, update on identity.refresh_token to brighttime_auth;
grant select on identity.youth_capability to brighttime_auth;
grant select on platform.tenant, platform.tenant_domain, platform.tenant_locale to brighttime_auth;
grant select, insert on platform.audit_event to brighttime_auth;
grant execute on function platform.current_tenant_id(), platform.current_actor_id(),
                          platform.has_actor(), platform.blind_index(text, bytea)
  to brighttime_auth;

-- Public finder (decision D13): SELECT on the search read model, nothing else.
-- USAGE on public for pg_trgm and PostGIS, and on platform for the text-search
-- configurations (platform.ts_en and the rest). No table grant outside
-- opportunity.listing_search and the catalogue's word list (D197), which holds only words of
-- published listings; the assertion at the end of this file enforces it.
grant usage on schema opportunity, public, platform to brighttime_finder;
grant select on opportunity.listing_search, opportunity.search_word to brighttime_finder;

-- Research / civic role: suppressed views only. No fact table, ever.
grant usage on schema analytics to brighttime_readonly;
revoke all on all tables in schema analytics from brighttime_readonly;
grant select on analytics.v_participation_by_neighbourhood to brighttime_readonly;
grant select on analytics.v_demand_gap to brighttime_readonly;
grant execute on function analytics.suppress(bigint, smallint) to brighttime_readonly;
grant execute on function analytics.min_cell(uuid, text) to brighttime_readonly;
grant usage on schema platform to brighttime_readonly;
grant select on platform.neighbourhood, platform.neighbourhood_name,
                platform.taxonomy_term, platform.taxonomy_term_name to brighttime_readonly;

-- ---------------------------------------------------------------------
-- Verification. This block FAILS the migration if any table in a module
-- schema has no row-level security. A new table without a policy is a
-- deployment error, not a code-review miss.
-- ---------------------------------------------------------------------
do $$
declare
  v_missing text;
begin
  select string_agg(format('%s.%s', n.nspname, c.relname), ', ' order by n.nspname, c.relname)
    into v_missing
  from pg_class c
  join pg_namespace n on n.oid = c.relnamespace
  where c.relkind in ('r','p')
    and n.nspname in ('platform','identity','directory','opportunity','enrollment',
                      'attendance','learning','community','workforce','landscape',
                      'analytics','notify','integration')
    and not c.relrowsecurity
    and c.relispartition = false;

  if v_missing is not null then
    raise exception 'tables without row-level security: %', v_missing
      using hint = 'add a tenant_id column, or register the table in layer 2 or layer 3 of 99-rls-and-grants.sql';
  end if;
end
$$;

-- Partitions inherit policies from the partitioned parent, but a partition
-- created later must also have RLS enabled; platform.ensure_audit_partitions
-- does that. Same for the analytics and search_event partitions.
do $$
declare
  r record;
begin
  for r in
    select n.nspname as sch, c.relname as tbl
    from pg_class c
    join pg_namespace n on n.oid = c.relnamespace
    where c.relispartition
      -- Tables only. A partitioned table's index partitions are relkind 'i' and
      -- cannot take ENABLE ROW SECURITY, so the kind must be restricted here.
      and c.relkind = 'r'
      and n.nspname in ('platform','opportunity','analytics')
  loop
    execute format('alter table %I.%I enable row level security', r.sch, r.tbl);
  end loop;
end
$$;

-- ---------------------------------------------------------------------
-- Verification for decision D13. FAILS the migration if:
--   * any brighttime role other than migrator and finder can bypass RLS, or
--   * brighttime_finder holds any privilege on any table other than SELECT
--     on opportunity.listing_search and opportunity.search_word (D197).
-- A role that bypasses RLS must never be able to reach a youth record. This
-- makes widening it a deployment failure rather than a review miss.
-- ---------------------------------------------------------------------
do $$
declare
  v_bypassers text;
  v_extra text;
begin
  select string_agg(rolname, ', ' order by rolname)
    into v_bypassers
  from pg_roles
  where rolname like 'brighttime\_%'
    and rolbypassrls
    and rolname not in ('brighttime_migrator', 'brighttime_finder');

  if v_bypassers is not null then
    raise exception 'roles that must not bypass RLS do: %', v_bypassers;
  end if;

  select string_agg(format('%s.%s (%s)', n.nspname, c.relname, p.privilege_type), ', ')
    into v_extra
  from pg_class c
  join pg_namespace n on n.oid = c.relnamespace
  cross join (values ('SELECT'), ('INSERT'), ('UPDATE'), ('DELETE'), ('TRUNCATE')) as p(privilege_type)
  where c.relkind in ('r', 'p', 'v', 'm')
    and n.nspname in ('platform','identity','directory','opportunity','enrollment',
                      'attendance','learning','community','workforce','landscape',
                      'analytics','notify','integration')
    and has_table_privilege('brighttime_finder', c.oid, p.privilege_type)
    and not (n.nspname = 'opportunity' and c.relname in ('listing_search', 'search_word') and p.privilege_type = 'SELECT');

  if v_extra is not null then
    raise exception 'brighttime_finder may read only opportunity.listing_search and opportunity.search_word, but also has: %', v_extra;
  end if;
end
$$;

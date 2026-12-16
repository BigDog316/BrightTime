-- =====================================================================
-- BrightTime :: 10 :: platform
-- Tenancy, branding, feature flags, geography, taxonomy, localisation,
-- media, audit, outbox, jobs, retention, public API clients.
-- =====================================================================
set search_path = platform, public;

-- ---------------------------------------------------------------------
-- Tenants
-- ---------------------------------------------------------------------
create table tenant (
  id                  uuid        primary key,
  slug                citext      not null,
  display_name        text        not null,
  region_name         text        not null,          -- 'Kettle County, New York'
  region_kind         text        not null,
  default_locale      text        not null,
  timezone            text        not null,          -- IANA, e.g. 'America/New_York'
  status              text        not null default 'provisioning',
  -- Branding and flags are genuinely open-ended per white-label deployment.
  branding            jsonb       not null default '{}'::jsonb,
  student_privacy_pack text       not null default 'us-ferpa-baseline',
  min_cell_size       smallint    not null default 10,
  -- How distances read to families (D185): 'mi' or 'km'. Every distance is kept in metres.
  distance_unit       text        not null default 'mi',
  -- The privacy notice's contact and where the data is kept (D168): shown to everyone, so the
  -- notice and the parents' bill of rights never name a person's own address.
  privacy_contact_email text,
  data_location       text,
  created_at          timestamptz not null default now(),
  updated_at          timestamptz not null default now(),
  constraint ux_tenant_slug unique (slug),
  constraint ck_tenant_status
    check (status in ('provisioning','active','suspended','archived')),
  constraint ck_tenant_region_kind
    check (region_kind in ('city','county','region','state','demo')),
  constraint ck_tenant_privacy_pack
    check (student_privacy_pack in ('us-ferpa-baseline','ny-ed-law-2d','ca-sopipa')),
  constraint ck_tenant_min_cell check (min_cell_size >= 5),
  constraint ck_tenant_distance_unit check (distance_unit in ('mi','km')),
  constraint ck_tenant_privacy_contact
    check (privacy_contact_email is null
           or (length(privacy_contact_email) <= 320 and privacy_contact_email ~ '^[^@\s]+@[^@\s]+\.[^@\s]+$')),
  constraint ck_tenant_data_location
    check (data_location is null or length(btrim(data_location)) between 2 and 200),
  constraint ck_tenant_locale check (default_locale ~ '^[a-z]{2}(-[A-Za-z0-9]{2,8})*$')
);
create trigger tenant_touch before update on tenant
  for each row execute function platform.touch_updated_at();

comment on column tenant.student_privacy_pack is
  'Selects the compliance policy pack: consent copy, retention defaults, breach-notification SLA, DPA requirements.';

create table tenant_domain (
  tenant_id  uuid   not null references tenant(id) on delete cascade,
  host       citext not null,
  is_primary boolean not null default false,
  constraint pk_tenant_domain primary key (host),
  constraint ck_tenant_domain_host check (host ~ '^[a-z0-9.-]+$')
);
create unique index ux_tenant_domain_primary
  on tenant_domain (tenant_id) where is_primary;

create table tenant_locale (
  tenant_id  uuid    not null references tenant(id) on delete cascade,
  locale     text    not null,
  is_default boolean not null default false,
  is_rtl     boolean not null default false,
  ts_config  text      not null default 'platform.ts_simple',
  sort_order smallint not null default 0,
  constraint pk_tenant_locale primary key (tenant_id, locale)
);
create unique index ux_tenant_locale_default
  on tenant_locale (tenant_id) where is_default;

create table feature_flag (
  tenant_id   uuid    not null references tenant(id) on delete cascade,
  key         text    not null,
  is_enabled  boolean not null default false,
  rollout     jsonb   not null default '{}'::jsonb,
  updated_at  timestamptz not null default now(),
  updated_by  uuid,
  constraint pk_feature_flag primary key (tenant_id, key),
  constraint ck_feature_flag_key check (key ~ '^[a-z][a-z0-9_.]{2,63}$')
);

-- ---------------------------------------------------------------------
-- Localisation overrides. Compiled .resx is the baseline; this table lets
-- an organiser retitle "Neighbourhood" to "Ward" without a deploy.
-- ---------------------------------------------------------------------
create table resource_override (
  tenant_id uuid not null references tenant(id) on delete cascade,
  locale    text not null,
  key       text not null,
  value     text not null,
  updated_at timestamptz not null default now(),
  updated_by uuid,
  constraint pk_resource_override primary key (tenant_id, locale, key),
  constraint ck_resource_override_locale check (locale ~ '^[a-z]{2}(-[A-Za-z0-9]{2,8})*$'),
  constraint ck_resource_override_key check (key ~ '^[a-z0-9_]+(\.[a-z0-9_]+)+$'),
  constraint ck_resource_override_value check (length(value) between 1 and 4000)
);

-- ---------------------------------------------------------------------
-- Geography
-- ---------------------------------------------------------------------
create table neighbourhood (
  id               uuid not null,
  tenant_id        uuid not null references tenant(id) on delete cascade,
  parent_id        uuid,
  code             citext not null,
  kind             text not null,
  boundary         geography(MultiPolygon, 4326),
  centroid         geography(Point, 4326),
  land_area_sqkm   numeric(10,3),
  source           text,
  effective_from   date,
  effective_to     date,
  created_at       timestamptz not null default now(),
  updated_at       timestamptz not null default now(),
  constraint pk_neighbourhood primary key (id),
  constraint fk_neighbourhood_parent foreign key (parent_id) references neighbourhood(id),
  constraint ux_neighbourhood_code unique (tenant_id, code),
  constraint ck_neighbourhood_kind check (kind in
    ('county','municipality','village','school_district','census_tract','neighbourhood','ward','custom')),
  constraint ck_neighbourhood_dates check (effective_to is null or effective_to > effective_from)
);
create index ix_neighbourhood_boundary on neighbourhood using gist (boundary);
create index ix_neighbourhood_tenant_kind on neighbourhood (tenant_id, kind);

-- Display names live in a side table so every geography is translatable.
create table neighbourhood_name (
  neighbourhood_id uuid not null references neighbourhood(id) on delete cascade,
  locale           text not null,
  name             text not null,
  constraint pk_neighbourhood_name primary key (neighbourhood_id, locale)
);

create table school_district (
  id        uuid primary key,
  tenant_id uuid not null references tenant(id) on delete cascade,
  name      text not null,
  nces_lea_id text,
  boundary  geography(MultiPolygon, 4326),
  constraint ux_school_district_name unique (tenant_id, name)
);

create table school (
  id          uuid primary key,
  tenant_id   uuid not null references tenant(id) on delete cascade,
  district_id uuid references school_district(id),
  name        text not null,
  nces_school_id text,
  grade_min   smallint,
  grade_max   smallint,
  location    geography(Point, 4326),
  neighbourhood_id uuid references neighbourhood(id),
  is_active   boolean not null default true,
  constraint ck_school_grades check (grade_min is null or grade_max is null or grade_min <= grade_max),
  constraint ux_school_name unique (tenant_id, name)
);
create index ix_school_location on school using gist (location);
create index ix_school_tenant_active on school (tenant_id) where is_active;

comment on table school is
  'Reference data only: school names and locations so youth can search "near my school". Holds no student records.';

-- ---------------------------------------------------------------------
-- Taxonomy. Tenant-configurable, so lookup tables rather than enums.
-- ---------------------------------------------------------------------
create table taxonomy_term (
  id          uuid primary key,
  tenant_id   uuid not null references tenant(id) on delete cascade,
  vocabulary  text not null,
  parent_id   uuid references taxonomy_term(id),
  code        citext not null,
  icon        text,
  colour      text,
  sort_order  smallint not null default 0,
  is_interest boolean not null default false,
  is_active   boolean not null default true,
  constraint ux_taxonomy_term_code unique (tenant_id, vocabulary, code),
  constraint ck_taxonomy_vocabulary check (vocabulary in
    ('category','interest','skill','accommodation','language','audience','quality_domain','asset_feature')),
  constraint ck_taxonomy_colour check (colour is null or colour ~ '^#[0-9a-fA-F]{6}$')
);
create index ix_taxonomy_term_tenant_vocab on taxonomy_term (tenant_id, vocabulary) where is_active;

create table taxonomy_term_name (
  term_id uuid not null references taxonomy_term(id) on delete cascade,
  locale  text not null,
  name    text not null,
  description text,
  constraint pk_taxonomy_term_name primary key (term_id, locale)
);

-- ---------------------------------------------------------------------
-- Media. Bytes live in S3-compatible storage; this is the metadata and
-- the safety gate. Nothing is servable until scan_state='clean' and,
-- for anything with a camera origin, exif_stripped_at is set. Every
-- column with a foreign key to media_object has an index of its own
-- (D181): the retention sweep looks each picture up in all of them, and
-- so does the key's own check when a picture is deleted.
-- ---------------------------------------------------------------------
create table media_object (
  id            uuid primary key,
  tenant_id     uuid not null references tenant(id) on delete cascade,
  object_key    text not null,
  content_type  text not null,
  byte_size     bigint not null,
  sha256        bytea not null,
  width         int,
  height        int,
  duration_ms   int,
  origin        text not null default 'upload',
  scan_state    text not null default 'pending',
  scan_detail   text,
  exif_stripped_at timestamptz,
  uploaded_by   uuid,
  visibility    text not null default 'private',
  -- When a public image's smaller copies were made (D106); null until then, and for the rest.
  sized_at      timestamptz,
  -- When it was virus-scanned (D123): as it was added, or by the jobs worker for one kept before.
  scanned_at    timestamptz,
  -- Since when nothing has pointed at it, as the nightly retention sweep found (D181); null while
  -- something does. Once that's past the tenant's media period, it goes with its bytes.
  unowned_since timestamptz,
  created_at    timestamptz not null default now(),
  constraint ux_media_object_key unique (tenant_id, object_key),
  constraint ck_media_size check (byte_size > 0 and byte_size <= 536870912),
  constraint ck_media_origin check (origin in ('upload','camera','import','generated')),
  constraint ck_media_scan check (scan_state in ('pending','clean','infected','failed','quarantined')),
  constraint ck_media_visibility check (visibility in ('private','org','tenant','public')),
  -- Camera-origin media must be stripped before it can ever be public.
  constraint ck_media_exif_before_public
    check (visibility <> 'public' or origin <> 'camera' or exif_stripped_at is not null)
);
create index ix_media_object_scan on media_object (scan_state) where scan_state <> 'clean';
create index ix_media_object_sha on media_object (tenant_id, sha256);
create index ix_media_object_unowned on media_object (tenant_id, unowned_since) where unowned_since is not null;

-- The bytes behind an object key, kept in the database (D103): in the same transaction and under
-- the same tenant policy as the metadata, and in the same backups. IObjectStore hides where they
-- live, so they can move to S3-compatible storage without the modules noticing. Images arrive
-- compressed, so the column skips TOAST compression and is stored out of line as it came.
create table media_blob (
  tenant_id     uuid not null references tenant(id) on delete cascade,
  object_key    text not null,
  content_type  text not null,
  bytes         bytea not null,
  sha256        bytea not null,
  created_at    timestamptz not null default now(),
  constraint pk_media_blob primary key (tenant_id, object_key),
  constraint ck_media_blob_size check (octet_length(bytes) between 1 and 536870912)
);
alter table media_blob alter column bytes set storage external;

-- A public image's smaller copies (D106): WebP, as wide as the size asked for and as tall as that
-- makes it, turned as it's shown. Made when the image is added, or by the jobs worker for one added
-- before; none for a size the image isn't wider than, so the original stands in. Its bytes are a
-- media_blob of their own, removed with the image.
create table media_variant (
  tenant_id     uuid not null references tenant(id) on delete cascade,
  media_id      uuid not null references media_object(id) on delete cascade,
  size          int not null,
  object_key    text not null,
  content_type  text not null,
  byte_size     bigint not null,
  sha256        bytea not null,
  width         int not null,
  height        int not null,
  created_at    timestamptz not null default now(),
  constraint pk_media_variant primary key (media_id, size),
  constraint ux_media_variant_key unique (tenant_id, object_key),
  constraint ck_media_variant_size check (size in (480, 1280)),
  constraint ck_media_variant_type check (content_type = 'image/webp'),
  constraint ck_media_variant_bytes check (byte_size > 0)
);
create index ix_media_object_unsized on media_object (tenant_id, id)
  where visibility = 'public' and scan_state = 'clean' and sized_at is null;
-- What the jobs worker has still to virus-scan: objects kept before D123.
create index ix_media_object_unscanned on media_object (tenant_id, id)
  where scan_state = 'clean' and scanned_at is null;

-- ---------------------------------------------------------------------
-- Audit log.
--
-- One row per *operation*, not per record: a roster read that touches 40
-- youth records writes one row carrying subject_ids. That keeps "audit
-- every read of a youth record" affordable. Range-partitioned monthly,
-- append-only by grant and by trigger.
-- ---------------------------------------------------------------------
create table audit_event (
  id            uuid        not null,
  occurred_at   timestamptz not null default now(),
  tenant_id     uuid        not null,
  actor_id      uuid,
  actor_kind    text        not null,
  actor_org_id  uuid,
  action        text        not null,          -- 'enrollment.roster.read'
  outcome       text        not null default 'allow',
  subject_kind  text,                          -- 'youth','application','post'
  subject_ids   uuid[],
  subject_count int         not null default 0,
  resource      text,                          -- 'GET /api/v1/orgs/{id}/rosters'
  reason        text,                          -- required for break-glass reads
  request_id    text,
  ip_hash       bytea,
  user_agent_hash bytea,
  detail        jsonb       not null default '{}'::jsonb,
  constraint pk_audit_event primary key (id, occurred_at),
  constraint ck_audit_actor_kind check (actor_kind in ('user','service','job','anonymous','integration')),
  constraint ck_audit_outcome check (outcome in ('allow','deny','error')),
  constraint ck_audit_subject_count check (subject_count >= 0),
  -- A deny or a break-glass read must say why.
  constraint ck_audit_reason_required
    check (outcome <> 'deny' or reason is not null)
) partition by range (occurred_at);

-- The DEFAULT partition is a safety net, not a destination. Once a row for
-- month M lands here, CREATE TABLE ... FOR VALUES for month M will fail with
-- a conflict, and the fix is a detach-move-reattach under lock. So
-- ensure_audit_partitions() runs four months ahead on a daily schedule, and
-- a non-empty default partition raises a health-check alert.
create table audit_event_default partition of audit_event default;

-- A partition is reachable by name, not only through audit_event, and two things on the parent
-- do not reach it that way: a statement-level trigger is not cloned to partitions, and the
-- schema-wide grants (and the owner's default privileges) give the application roles UPDATE and
-- DELETE on every table, partitions included. So each partition gets its own append-only
-- trigger and loses every grant: the roles write through the parent, which routes the row.
create or replace function platform.seal_audit_partition(p_name text)
  returns void language plpgsql
  security definer set search_path = pg_catalog, platform as $fn$
begin
  if not exists (select 1 from pg_trigger t join pg_class c on c.oid = t.tgrelid
                  where c.relname = p_name and c.relnamespace = 'platform'::regnamespace
                    and t.tgname = 'audit_partition_append_only') then
    execute format(
      'create trigger audit_partition_append_only before update or delete or truncate on platform.%I '
      'for each statement execute function platform.deny_write()', p_name);
  end if;
  execute format('revoke all on platform.%I from public, brighttime_app, brighttime_jobs, brighttime_auth, brighttime_readonly, brighttime_finder', p_name);
end
$fn$;

-- Partitions are created a quarter ahead by platform.ensure_audit_partitions(), which the
-- jobs worker calls daily. SECURITY DEFINER because creating a table is the owner's right, not
-- the worker's; execute is granted to brighttime_jobs alone (99-rls-and-grants.sql), and the
-- function takes nothing but a month count.
create or replace function platform.ensure_audit_partitions(p_months int default 4)
  returns void language plpgsql
  security definer set search_path = pg_catalog, platform as $fn$
declare
  v_start date := date_trunc('month', now())::date;
  v_i     int;
  v_from  date;
  v_to    date;
  v_name  text;
begin
  for v_i in 0 .. greatest(p_months, 1) - 1 loop
    v_from := (v_start + (v_i || ' month')::interval)::date;
    v_to   := (v_from + interval '1 month')::date;
    v_name := format('audit_event_%s', to_char(v_from, 'YYYYMM'));
    if not exists (select 1 from pg_class where relname = v_name and relnamespace = 'platform'::regnamespace) then
      execute format(
        'create table platform.%I partition of platform.audit_event for values from (%L) to (%L)',
        v_name, v_from, v_to);
      execute format('create index %I on platform.%I (tenant_id, occurred_at desc)',
        'ix_' || v_name || '_tenant_time', v_name);
      execute format('create index %I on platform.%I (actor_id, occurred_at desc)',
        'ix_' || v_name || '_actor', v_name);
      execute format('create index %I on platform.%I using gin (subject_ids)',
        'ix_' || v_name || '_subjects', v_name);
      execute format('alter table platform.%I enable row level security', v_name);
      execute format('alter table platform.%I force row level security', v_name);
      perform platform.seal_audit_partition(v_name);
    end if;
  end loop;
end
$fn$;

-- Rows in the default partition mean a month arrived before its partition did; the worker
-- raises an alarm. SECURITY DEFINER so it can count across tenants, returning only a number.
create or replace function platform.audit_default_partition_rows()
  returns bigint language sql stable
  security definer set search_path = pg_catalog, platform as $fn$
  select count(*) from platform.audit_event_default
$fn$;
select platform.ensure_audit_partitions(4);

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

create index ix_audit_event_default_tenant on audit_event_default (tenant_id, occurred_at desc);

-- Append-only, with one way through (Q5, D164): platform.pseudonymise_audit() may replace an
-- erased person's id. It runs as the owner and says so by a setting it holds for its own
-- statement; no application role may UPDATE the table, so the setting alone opens nothing.
-- A statement on the parent fires only the parent's statement triggers, so the partitions keep
-- deny_write() for anything that names them directly.
create or replace function platform.audit_append_only() returns trigger
  language plpgsql
as $fn$
begin
  if tg_op = 'UPDATE' and current_setting('brighttime.audit_pseudonymising', true) = 'on' then
    return null;
  end if;
  raise exception 'relation %.% is append-only', tg_table_schema, tg_table_name
    using errcode = '42501';
end
$fn$;

create trigger audit_event_append_only
  before update or delete or truncate on audit_event
  for each statement execute function platform.audit_append_only();
select platform.seal_audit_partition('audit_event_default');

-- An erased person's id, wherever the current tenant's audit names it (as actor, among the
-- subjects, or in the detail), becomes one new random id: the entries stay, and stay together,
-- but no longer lead to them (Q5, D164). The new id is kept nowhere. Only the worker may call it.
create or replace function platform.pseudonymise_audit(p_person uuid)
  returns bigint language plpgsql
  security definer set search_path = pg_catalog, platform as $fn$
declare
  v_tenant uuid := platform.current_tenant_id();
  v_new    uuid := gen_random_uuid();
  v_text   text := p_person::text;
  v_count  bigint;
begin
  if v_tenant is null or p_person is null then
    raise exception 'pseudonymise_audit needs a tenant and a person' using errcode = '22023';
  end if;
  perform set_config('brighttime.audit_pseudonymising', 'on', true);
  update platform.audit_event
     set actor_id    = case when actor_id = p_person then v_new else actor_id end,
         subject_ids = array_replace(subject_ids, p_person, v_new),
         detail      = case when strpos(detail::text, v_text) > 0
                            then replace(detail::text, v_text, v_new::text)::jsonb else detail end
   where tenant_id = v_tenant
     and (actor_id = p_person or p_person = any(subject_ids) or strpos(detail::text, v_text) > 0);
  get diagnostics v_count = row_count;
  perform set_config('brighttime.audit_pseudonymising', 'off', true);
  return v_count;
end
$fn$;

-- ---------------------------------------------------------------------
-- Transactional outbox. Modules never call each other's tables; they
-- publish here in the same transaction as the state change.
-- ---------------------------------------------------------------------
create table outbox_message (
  id            bigint generated always as identity primary key,
  message_id    uuid not null,
  tenant_id     uuid not null,
  occurred_at   timestamptz not null default now(),
  source_module text not null,
  message_type  text not null,
  payload       jsonb not null,
  trace_context text,
  processed_at  timestamptz,
  attempts      smallint not null default 0,
  last_error    text,
  constraint ux_outbox_message_id unique (message_id)
);
-- Partial index keeps the hot set tiny regardless of table size.
create index ix_outbox_pending on outbox_message (occurred_at)
  where processed_at is null;

-- ---------------------------------------------------------------------
-- Background jobs. Postgres-backed, claimed with FOR UPDATE SKIP LOCKED.
-- ---------------------------------------------------------------------
-- Payloads carry identifiers (a listing id), never personal data: the worker reads
-- jobs across tenants, and a payload is not field-encrypted.
create table job (
  id            uuid primary key,
  tenant_id     uuid,                       -- null for platform-wide jobs
  queue         text not null default 'default',
  job_type      text not null,
  payload       jsonb not null default '{}'::jsonb,
  state         text not null default 'ready',
  priority      smallint not null default 100,
  run_after     timestamptz not null default now(),
  attempts      smallint not null default 0,
  max_attempts  smallint not null default 10,
  locked_by     text,
  locked_at     timestamptz,
  lock_expires_at timestamptz,
  last_error    text,
  unique_key    text,
  created_at    timestamptz not null default now(),
  completed_at  timestamptz,
  constraint ck_job_state check (state in ('ready','running','succeeded','failed','cancelled','dead')),
  constraint ck_job_attempts check (attempts >= 0 and attempts <= max_attempts + 1),
  constraint ck_job_lock check ((state = 'running') = (locked_by is not null))
);
-- The claim index: one covering partial index is all the dequeue needs.
create index ix_job_claim on job (queue, priority, run_after)
  where state = 'ready';
create index ix_job_reaper on job (lock_expires_at) where state = 'running';
-- Debounce: a second "reproject listing X" collapses into one that has not started.
-- Deliberately 'ready' only. A job that is already running may have read the old
-- state, so an edit arriving while it runs must queue a fresh job; collapsing it
-- into the running one would lose that edit.
create unique index ux_job_unique_key on job (unique_key)
  where unique_key is not null and state = 'ready';

create table job_schedule (
  id         uuid primary key,
  tenant_id  uuid,
  job_type   text not null,
  cron       text not null,
  timezone   text not null default 'UTC',
  payload    jsonb not null default '{}'::jsonb,
  is_enabled boolean not null default true,
  last_run_at timestamptz,
  next_run_at timestamptz,
  constraint ux_job_schedule unique (tenant_id, job_type, cron)
);

-- ---------------------------------------------------------------------
-- Retention, export, deletion. Self-service rights plus automated purge.
-- ---------------------------------------------------------------------
create table retention_policy (
  tenant_id   uuid not null references tenant(id) on delete cascade,
  data_class  text not null,
  retain_days int  not null,
  action      text not null default 'delete',
  legal_basis text,
  updated_at  timestamptz not null default now(),
  updated_by  uuid,
  constraint pk_retention_policy primary key (tenant_id, data_class),
  constraint ck_retention_days check (retain_days between 1 and 36500),
  constraint ck_retention_action check (action in ('delete','anonymise','archive')),
  constraint ck_retention_data_class check (data_class in
    ('search_log','attendance','application','message','community_post','media',
     'audit','learner_portfolio','field_observation','survey_response','notification_delivery','household',
     'daily_email_item'))
);

-- Q4's defaults (D176): every tenant starts with these, however it's made, and changes them as its
-- own. A data class with no row is kept until the county sets a period: learner portfolios (the
-- young person's own, deleted on request) and field observations (public-asset data) have none.
-- A household nobody has used for its period has its owner's account deleted, after notice (D186).
-- A notification that waited for a daily email that never went is forgotten after a week (D196).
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

-- Subject requests live in identity.subject_request (D163), beside the accounts and guardian
-- links they're about.

-- ---------------------------------------------------------------------
-- Barriers reported from the accessibility statement (D169): anyone, signed in or not, says
-- where something on the site or app got in their way. No account is recorded; an email address
-- is kept only if they leave one for a reply, and only until the report is closed.
-- ---------------------------------------------------------------------
create table accessibility_report (
  id             uuid primary key,
  tenant_id      uuid not null references tenant(id) on delete cascade,
  received_at    timestamptz not null default now(),
  page           text,
  what_happened  text not null,
  assistive_tech text,
  contact_email  text,
  locale         text not null,
  state          text not null default 'open',
  closed_at      timestamptz,
  closed_by      uuid,
  outcome        text,
  note           text,
  constraint ck_accessibility_report_page check (page is null or length(btrim(page)) between 1 and 500),
  constraint ck_accessibility_report_what check (length(btrim(what_happened)) between 10 and 4000),
  constraint ck_accessibility_report_tech check (assistive_tech is null or length(btrim(assistive_tech)) between 1 and 200),
  constraint ck_accessibility_report_contact
    check (contact_email is null or (length(contact_email) <= 320 and contact_email ~ '^[^@\s]+@[^@\s]+\.[^@\s]+$')),
  constraint ck_accessibility_report_locale check (locale ~ '^[a-z]{2,3}(-[A-Za-z]{2,4})?$'),
  constraint ck_accessibility_report_state check (state in ('open','closed')),
  constraint ck_accessibility_report_outcome check (outcome is null or outcome in ('fixed','planned','workaround','not_reproduced','duplicate')),
  constraint ck_accessibility_report_note check (note is null or length(btrim(note)) between 1 and 2000),
  -- Closed says by whom, when and how; and the reply address goes with it.
  constraint ck_accessibility_report_closed
    check ((state = 'closed') = (closed_at is not null and closed_by is not null and outcome is not null)
           and (state = 'open' or contact_email is null))
);

create index ix_accessibility_report_state on accessibility_report (tenant_id, state, received_at desc);

-- ---------------------------------------------------------------------
-- Public read API clients and widget embeds.
-- ---------------------------------------------------------------------
create table api_client (
  id             uuid primary key,
  tenant_id      uuid not null references tenant(id) on delete cascade,
  name           text not null,
  client_id      citext not null,
  secret_hash    bytea,
  scopes         text[] not null default '{}',
  rate_limit_per_min int not null default 60,
  allowed_origins text[] not null default '{}',
  contact_email  text,
  is_enabled     boolean not null default true,
  created_at     timestamptz not null default now(),
  revoked_at     timestamptz,
  -- D149: who made it, and when its key last changed (the secret itself is never kept).
  created_by     uuid,
  key_rotated_at timestamptz,
  updated_at     timestamptz not null default now(),
  -- D205: the last day, in the county's time, the key works; none, and it doesn't run out.
  expires_on     date,
  -- D206: the last day its contact was emailed of: warned it was coming, and told it had passed.
  contact_warned_for date,
  contact_lapsed_for date,
  constraint ux_api_client_client_id unique (client_id),
  constraint ck_api_client_name check (length(btrim(name)) between 1 and 200),
  constraint ck_api_client_rate check (rate_limit_per_min between 1 and 6000),
  constraint ck_api_client_secret check (revoked_at is not null or secret_hash is not null),
  -- Hard stop: the public API may never be granted a youth-data scope.
  constraint ck_api_client_scopes
    check (scopes <@ array['listings.read','orgs.read','taxonomy.read','geography.read','collections.read','ical.read'])
);

-- ---------------------------------------------------------------------
-- ASP.NET Core data protection's key ring, shared by every instance of a
-- host (cookies, antiforgery, passkey ceremonies). Each key is encrypted at
-- rest under a vault key (Security:Keys, D32) before it is written here, so
-- the table holds no usable key material and no tenant data.
-- ---------------------------------------------------------------------
create table data_protection_key (
  id            bigint generated always as identity primary key,
  friendly_name text not null,
  xml           text not null,
  created_at    timestamptz not null default now(),
  constraint ux_data_protection_key_name unique (friendly_name)
);

-- What the nightly re-encryption pass found (D159): for each encrypted column, how many values
-- are still under each data-key version. Replaced for the tenant whenever a pass finishes. A
-- version with no values in any tenant, after every host has run with the newer one, can be
-- retired. The worker writes it; operators read it as the owner (docs/technical/operations.md).
create table field_key_status (
  tenant_id       uuid not null references tenant(id) on delete cascade,
  column_name     text not null,
  key_version     smallint not null,
  value_count     bigint not null,
  current_version smallint not null,
  checked_at      timestamptz not null default now(),
  constraint pk_field_key_status primary key (tenant_id, column_name, key_version),
  constraint ck_field_key_status_count check (value_count > 0),
  constraint ck_field_key_status_column check (column_name ~ '^[a-z_]+\.[a-z0-9_]+\.[a-z0-9_]+_enc$')
);

create table blind_index_key (
  id          smallint primary key,
  key_ref     text not null,         -- KMS/vault reference, never the key itself
  algorithm   text not null default 'hmac-sha256',
  activated_at timestamptz not null default now(),
  retired_at  timestamptz,
  constraint ck_blind_index_single_active
    check (retired_at is null or retired_at > activated_at)
);

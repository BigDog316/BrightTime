-- =====================================================================
-- BrightTime :: migration 0000 :: the baseline (D171)
--
-- A frozen copy of db/schema as it stood at commit 9618bdc (decisions through D170), its
-- files in order. Never edit it: a database that has applied it records its checksum, and
-- the migrator refuses to run once the file changes. Change the schema by editing db/schema
-- and adding the next numbered file beside this one (docs/technical/development.md).
--
-- Runs as a superuser, or a role that may create these extensions and roles.
-- =====================================================================

-- ---------------------------------------------------------------------
-- db/schema/00-extensions-roles.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 00 :: extensions, roles, text-search configs, helpers
-- Target: PostgreSQL 18 (minimum 15 for UNIQUE NULLS NOT DISTINCT,
--         minimum 13 for btree_gin uuid support). PostGIS 3.6.
-- Run as superuser. Everything after this file runs as brighttime_migrator.
-- =====================================================================

-- ---------------------------------------------------------------------
-- Extensions
-- ---------------------------------------------------------------------
create extension if not exists postgis;          -- geography, geometry
create extension if not exists pg_trgm;          -- fuzzy / typo tolerance
create extension if not exists btree_gin;        -- scalar keys inside GIN indexes
create extension if not exists btree_gist;       -- scalar keys inside GiST / EXCLUDE
create extension if not exists unaccent;         -- diacritic folding
create extension if not exists citext;           -- case-insensitive slugs, emails
create extension if not exists pgcrypto;         -- digest() for blind indexes/hashes

-- NOTE: we deliberately do NOT use pgcrypto's pgp_sym_encrypt for field-level
-- encryption. Application-side AES-256-GCM keeps key material out of the
-- database process, out of query text, and out of WAL. See docs/plan/07-threat-model.md.

-- ---------------------------------------------------------------------
-- Roles
--   brighttime_owner     : owns every object. No login.
--   brighttime_migrator  : runs DDL and data backfills. BYPASSRLS so that
--                          backfills can touch all tenants. No login.
--   brighttime_app        : the runtime connection. NOT an owner, NOT BYPASSRLS,
--                          so FORCE ROW LEVEL SECURITY actually binds it.
--   brighttime_auth       : the authentication path ONLY. Needed because
--                          login, registration and password reset must read
--                          identity.app_user BEFORE an actor exists, so this
--                          role is the one principal exempt from the
--                          "requires authenticated actor" RESTRICTIVE policy.
--                          Its grants are narrow (see 99-rls-and-grants.sql):
--                          the Identity stores and nothing else.
--   brighttime_finder     : the public finder's read path, and nothing else.
--                          BYPASSRLS, with SELECT on opportunity.listing_search
--                          only. Decision D13: the tenant policy is a security
--                          barrier that stops the planner using the search
--                          indexes. Isolation on this path rests on the tenant
--                          predicate SearchQueryBuilder always emits.
--                          Attributes are not inherited, so the application
--                          enters it with SET LOCAL ROLE inside the finder's
--                          own transaction; the bypass ends when it commits.
--                          99-rls-and-grants.sql fails the migration if this
--                          role ever gains a privilege on any other table.
--   brighttime_readonly   : analytics / research exports. SELECT on
--                          analytics schema only.
--   brighttime_jobs       : background worker. Same RLS posture as _app but
--                          may set tenant context per job.
-- Login users are created by deployment and GRANTed into these group roles,
-- so credentials never appear in migrations.
-- ---------------------------------------------------------------------
do $$
begin
  if not exists (select 1 from pg_roles where rolname = 'brighttime_owner') then
    create role brighttime_owner nologin;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'brighttime_migrator') then
    create role brighttime_migrator nologin bypassrls;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'brighttime_app') then
    create role brighttime_app nologin noinherit;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'brighttime_jobs') then
    create role brighttime_jobs nologin noinherit;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'brighttime_auth') then
    create role brighttime_auth nologin noinherit;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'brighttime_finder') then
    create role brighttime_finder nologin noinherit bypassrls;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'brighttime_readonly') then
    create role brighttime_readonly nologin noinherit;
  end if;
end
$$;

grant brighttime_owner to brighttime_migrator;

-- ---------------------------------------------------------------------
-- Schemas (one per module; see docs/plan/01-architecture.md)
-- ---------------------------------------------------------------------
create schema if not exists platform    authorization brighttime_owner;
create schema if not exists identity    authorization brighttime_owner;
create schema if not exists directory   authorization brighttime_owner;
create schema if not exists opportunity authorization brighttime_owner;
create schema if not exists enrollment  authorization brighttime_owner;
create schema if not exists attendance  authorization brighttime_owner;
create schema if not exists learning    authorization brighttime_owner;
create schema if not exists community   authorization brighttime_owner;
create schema if not exists workforce   authorization brighttime_owner;
create schema if not exists landscape   authorization brighttime_owner;
create schema if not exists analytics   authorization brighttime_owner;
create schema if not exists notify      authorization brighttime_owner;
create schema if not exists integration authorization brighttime_owner;

-- Nobody gets anything by default; 99-rls-and-grants.sql grants explicitly.
revoke all on schema public from public;

-- ---------------------------------------------------------------------
-- Text search configurations
--
-- Only English and Spanish have real Snowball stemmers in core Postgres.
-- Chinese, Bengali, Haitian Creole and Arabic get `simple` + unaccent, and
-- lean on the pg_trgm index for recall. See docs/plan/08-decisions.md D6.
-- ---------------------------------------------------------------------
create text search configuration platform.ts_en (copy = pg_catalog.english);
alter text search configuration platform.ts_en
  alter mapping for hword, hword_part, word with unaccent, english_stem;

create text search configuration platform.ts_es (copy = pg_catalog.spanish);
alter text search configuration platform.ts_es
  alter mapping for hword, hword_part, word with unaccent, spanish_stem;

create text search configuration platform.ts_simple (copy = pg_catalog.simple);
alter text search configuration platform.ts_simple
  alter mapping for hword, hword_part, word with unaccent, simple;

-- ---------------------------------------------------------------------
-- Session context helpers.
--
-- The application sets these with set_config(key, value, is_local => true)
-- inside the request transaction, never at session level: a pooled
-- connection must not carry tenant context into the next request.
-- STABLE + PARALLEL SAFE so the planner can inline them into RLS
-- predicates. We cannot mark them LEAKPROOF (superuser only); the
-- consequence is that RLS-qualified views may not push some quals down.
-- ---------------------------------------------------------------------
create or replace function platform.current_tenant_id() returns uuid
  language sql stable parallel safe
as $fn$
  select nullif(current_setting('brighttime.tenant_id', true), '')::uuid
$fn$;

create or replace function platform.current_actor_id() returns uuid
  language sql stable parallel safe
as $fn$
  select nullif(current_setting('brighttime.actor_id', true), '')::uuid
$fn$;

-- True when a human (not an unauthenticated public request) is behind the
-- transaction. Used by the extra RLS guard on youth-record tables.
create or replace function platform.has_actor() returns boolean
  language sql stable parallel safe
as $fn$
  select platform.current_actor_id() is not null
$fn$;

-- ---------------------------------------------------------------------
-- Generic triggers
-- ---------------------------------------------------------------------
create or replace function platform.touch_updated_at() returns trigger
  language plpgsql
as $fn$
begin
  -- The re-encryption pass (D159) writes the same value under a newer key: nobody changed the row.
  if current_setting('brighttime.reencrypting', true) = 'on' then
    return new;
  end if;
  new.updated_at := now();
  return new;
end
$fn$;

create or replace function platform.deny_write() returns trigger
  language plpgsql
as $fn$
begin
  raise exception 'relation %.% is append-only', tg_table_schema, tg_table_name
    using errcode = '42501';
end
$fn$;

-- Blind index for equality lookup on encrypted values (phone, external ids).
-- Keyed HMAC, not a bare digest, so the output is not a dictionary target.
-- The application derives the key from one fixed data-key version, Security:IndexKeyVersion
-- (D159); changing it needs a re-index job, not yet built.
create or replace function platform.blind_index(p_value text, p_key bytea)
  returns bytea
  language sql immutable parallel safe
as $fn$
  select hmac(convert_to(lower(btrim(p_value)), 'UTF8'), p_key, 'sha256')
$fn$;

comment on function platform.blind_index(text, bytea) is
  'Deterministic lookup token for an application-encrypted column. Never a substitute for encryption.';

-- ---------------------------------------------------------------------
-- db/schema/10-platform.sql
-- ---------------------------------------------------------------------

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
-- for anything with a camera origin, exif_stripped_at is set.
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
     'audit','learner_portfolio','field_observation','survey_response','notification_delivery'))
);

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

-- ---------------------------------------------------------------------
-- db/schema/20-identity.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 20 :: identity
-- ASP.NET Core Identity stores, passkeys, guardianship, COPPA consent,
-- youth capability gating, restricted contacts.
--
-- Data minimisation notes that are enforced here, not just documented:
--   * No youth home address or home coordinates column exists anywhere.
--     "Distance from my address" geocodes in-request and discards.
--   * date_of_birth is application-encrypted; birth_month (first of month)
--     is the only plaintext derivative, enough for age-band search.
--   * phone is encrypted with an HMAC blind index for lookup.
-- =====================================================================
set search_path = identity, public;

-- ---------------------------------------------------------------------
-- Users. Per-tenant, not global: a white-label region is a separate
-- data controller, so one person in two regions is two accounts.
-- See docs/plan/08-decisions.md D9.
-- ---------------------------------------------------------------------
create table app_user (
  id                    uuid primary key,
  tenant_id             uuid not null references platform.tenant(id) on delete restrict,
  user_name             citext not null,
  normalized_user_name  citext not null,
  email                 citext,
  normalized_email      citext,
  email_confirmed       boolean not null default false,
  password_hash         text,
  security_stamp        text not null,
  concurrency_stamp     text not null,
  phone_enc             bytea,
  phone_blind_index     bytea,
  phone_key_id          smallint references platform.blind_index_key(id),
  phone_confirmed       boolean not null default false,
  two_factor_enabled    boolean not null default false,
  lockout_end           timestamptz,
  lockout_enabled       boolean not null default true,
  access_failed_count   int not null default 0,
  -- BrightTime additions
  account_kind          text not null default 'adult',
  status                text not null default 'active',
  locale                text,
  date_of_birth_enc     bytea,
  birth_month           date,
  age_band              text,
  neighbourhood_id      uuid references platform.neighbourhood(id),
  home_school_id        uuid references platform.school(id),
  last_login_at         timestamptz,
  terms_accepted_at     timestamptz,
  created_at            timestamptz not null default now(),
  updated_at            timestamptz not null default now(),
  deleted_at            timestamptz,
  -- When a moderator's suspension ends (D119): a job booked for then makes the account active again.
  suspended_until       timestamptz,
  constraint ux_app_user_name unique (tenant_id, normalized_user_name),
  constraint ux_app_user_email unique (tenant_id, normalized_email),
  constraint ck_app_user_kind check (account_kind in ('adult','youth','child')),
  constraint ck_app_user_status check (status in
    ('pending_consent','active','suspended','locked','deactivated','deleted')),
  constraint ck_app_user_age_band check (age_band is null or age_band in
    ('under_6','6_8','9_12','13_14','15_17','18_24','adult')),
  constraint ck_app_user_birth_month check (birth_month is null or birth_month = date_trunc('month', birth_month)),
  -- A child account cannot be active without consent; enforced jointly with
  -- the trigger below. A child account never gets a password of its own.
  constraint ck_app_user_child_no_password
    check (account_kind <> 'child' or password_hash is null),
  constraint ck_app_user_phone_pair
    check ((phone_enc is null) = (phone_blind_index is null)),
  constraint ck_app_user_deleted
    check ((status = 'deleted') = (deleted_at is not null)),
  constraint ck_app_user_suspended_until
    check (suspended_until is null or status = 'suspended')
);
create index ix_app_user_tenant_status on app_user (tenant_id, status);
create index ix_app_user_phone_bi on app_user (tenant_id, phone_blind_index)
  where phone_blind_index is not null;
create index ix_app_user_birth_month on app_user (tenant_id, birth_month)
  where account_kind in ('youth','child');
create trigger app_user_touch before update on app_user
  for each row execute function platform.touch_updated_at();

comment on column app_user.birth_month is
  'Month of birth only. Exact DOB lives encrypted in date_of_birth_enc and is decrypted solely for eligibility evaluation.';

create table app_role (
  id                uuid primary key,
  tenant_id         uuid not null references platform.tenant(id) on delete cascade,
  name              citext not null,
  normalized_name   citext not null,
  concurrency_stamp text not null,
  is_system         boolean not null default false,
  constraint ux_app_role_name unique (tenant_id, normalized_name)
);

create table app_user_role (
  user_id uuid not null references app_user(id) on delete cascade,
  role_id uuid not null references app_role(id) on delete cascade,
  granted_at timestamptz not null default now(),
  granted_by uuid references app_user(id),
  constraint pk_app_user_role primary key (user_id, role_id)
);
create index ix_app_user_role_role on app_user_role (role_id);

create table app_role_claim (
  id         bigint generated always as identity primary key,
  role_id    uuid not null references app_role(id) on delete cascade,
  claim_type text not null,
  claim_value text not null,
  constraint ux_app_role_claim unique (role_id, claim_type, claim_value)
);

create table app_user_claim (
  id         bigint generated always as identity primary key,
  user_id    uuid not null references app_user(id) on delete cascade,
  claim_type text not null,
  claim_value text not null,
  constraint ux_app_user_claim unique (user_id, claim_type, claim_value)
);

create table app_user_login (
  login_provider        text not null,
  provider_key          text not null,
  provider_display_name text,
  user_id               uuid not null references app_user(id) on delete cascade,
  linked_at             timestamptz not null default now(),
  constraint pk_app_user_login primary key (login_provider, provider_key)
);
create index ix_app_user_login_user on app_user_login (user_id);

create table app_user_token (
  user_id        uuid not null references app_user(id) on delete cascade,
  login_provider text not null,
  name           text not null,
  value          text,
  constraint pk_app_user_token primary key (user_id, login_provider, name)
);

-- An external identity on its way to the app that asked to connect it (D162):
-- the web finishes the provider's flow, keeps who the provider said it was
-- here for two minutes under a hash of a one-time code bound to the app's
-- PKCE challenge, and the signed-in app redeems it through the API. Nobody's
-- account is named: the account is whoever redeems it with the verifier.
create table external_link_code (
  code_hash             bytea primary key,
  tenant_id             uuid not null references platform.tenant(id) on delete cascade,
  login_provider        text not null,
  provider_key          text not null,
  provider_display_name text not null,
  provider              text not null,
  code_challenge        text not null,
  expires_at            timestamptz not null,
  constraint ck_external_link_code_hash check (octet_length(code_hash) = 32),
  constraint ck_external_link_code_challenge check (code_challenge ~ '^[A-Za-z0-9_-]{43}$')
);
create index ix_external_link_code_expires on external_link_code (tenant_id, expires_at);

-- ---------------------------------------------------------------------
-- Passkeys (WebAuthn level 2). Preferred credential for youth accounts:
-- nothing to phish, nothing to reuse from another site.
-- ---------------------------------------------------------------------
create table user_credential (
  id              uuid primary key,
  user_id         uuid not null references app_user(id) on delete cascade,
  credential_id   bytea not null,
  public_key      bytea not null,
  signature_counter bigint not null default 0,
  aaguid          uuid,
  transports      text[] not null default '{}',
  attestation_fmt text,
  is_backed_up    boolean not null default false,
  is_user_verifying boolean not null default false,
  friendly_name   text,
  created_at      timestamptz not null default now(),
  last_used_at    timestamptz,
  revoked_at      timestamptz,
  constraint ux_user_credential_cred_id unique (credential_id)
);
create index ix_user_credential_user on user_credential (user_id) where revoked_at is null;

-- ---------------------------------------------------------------------
-- Refresh tokens for the mobile app. Rotating, family-chained so that a
-- replayed token invalidates the whole family.
-- ---------------------------------------------------------------------
create table refresh_token (
  id            uuid primary key,
  user_id       uuid not null references app_user(id) on delete cascade,
  family_id     uuid not null,
  token_hash    bytea not null,
  device_id     text,
  -- How the family's sign-in was proved. Every token in a family carries it, so a refreshed
  -- session keeps its original method and time and never counts as a fresh sign-in.
  auth_method   text not null default 'password',
  issued_at     timestamptz not null default now(),
  expires_at    timestamptz not null,
  used_at       timestamptz,
  revoked_at    timestamptz,
  revoked_reason text,
  constraint ux_refresh_token_hash unique (token_hash),
  constraint ck_refresh_token_expiry check (expires_at > issued_at)
);
create index ix_refresh_token_family on refresh_token (family_id);
-- Signing out everywhere, and a password reset, revoke every live token a person holds.
create index ix_refresh_token_user on refresh_token (user_id) where revoked_at is null;
create index ix_refresh_token_sweep on refresh_token (expires_at) where revoked_at is null;

-- ---------------------------------------------------------------------
-- Guardianship
-- ---------------------------------------------------------------------
create table guardian_link (
  id                  uuid primary key,
  tenant_id           uuid not null references platform.tenant(id) on delete cascade,
  guardian_user_id    uuid not null references app_user(id) on delete cascade,
  child_user_id       uuid not null references app_user(id) on delete cascade,
  relationship        text not null,
  status              text not null default 'pending',
  verification_method text,
  verified_at         timestamptz,
  verified_by         uuid references app_user(id),
  is_primary          boolean not null default false,
  can_manage_profile  boolean not null default true,
  can_enroll          boolean not null default true,
  can_view_activity   boolean not null default true,
  revoked_at          timestamptz,
  revoked_reason      text,
  created_at          timestamptz not null default now(),
  -- Email plus (D31): the SHA-256 of the single-use token in the guardian's consent email,
  -- never the token. Only a pending link has one; verifying (by either method) or revoking
  -- clears it, and a new email replaces it.
  email_token_hash       bytea,
  email_token_issued_at  timestamptz,
  email_token_expires_at timestamptz,
  constraint ux_guardian_link unique (guardian_user_id, child_user_id),
  constraint ck_guardian_link_self check (guardian_user_id <> child_user_id),
  constraint ck_guardian_relationship check (relationship in
    ('parent','legal_guardian','foster_parent','kinship_caregiver','case_worker','other')),
  constraint ck_guardian_status check (status in ('pending','verified','rejected','revoked','expired')),
  constraint ck_guardian_verified check ((status = 'verified') = (verified_at is not null)),
  constraint ck_guardian_email_token check (
    (email_token_hash is null) = (email_token_issued_at is null)
    and (email_token_hash is null) = (email_token_expires_at is null)
    and (email_token_hash is null or (status = 'pending' and revoked_at is null
                                      and email_token_expires_at > email_token_issued_at))),
  constraint ck_guardian_method check (verification_method is null or verification_method in
    ('email_plus','payment_card_verification','government_id_match','signed_form_review','org_attested','district_roster'))
);
create index ix_guardian_link_child on guardian_link (child_user_id) where status = 'verified';
create index ix_guardian_link_guardian on guardian_link (guardian_user_id) where status = 'verified';
create unique index ux_guardian_link_primary on guardian_link (child_user_id)
  where is_primary and status = 'verified';

-- ---------------------------------------------------------------------
-- COPPA verifiable parental consent, scoped and revocable.
-- One row per (child, scope). Absence of a row means "not consented".
-- ---------------------------------------------------------------------
create table parental_consent (
  id                uuid primary key,
  tenant_id         uuid not null references platform.tenant(id) on delete cascade,
  child_user_id     uuid not null references app_user(id) on delete cascade,
  guardian_user_id  uuid not null references app_user(id) on delete restrict,
  guardian_link_id  uuid not null references guardian_link(id) on delete restrict,
  scope             text not null,
  method            text not null,
  granted_at        timestamptz not null default now(),
  expires_at        timestamptz,
  revoked_at        timestamptz,
  revoked_reason    text,
  evidence_media_id uuid references platform.media_object(id),
  consent_text_hash bytea not null,
  ip_hash           bytea,
  user_agent_hash   bytea,
  constraint ck_parental_consent_scope check (scope in
    ('account','enrollment','attendance_photo','community_participation','showcase_publication',
     'media_capture','messaging','district_data_share','research_use','location_use')),
  constraint ck_parental_consent_method check (method in
    ('email_plus','payment_card_verification','government_id_match','signed_form_review','video_call_review')),
  constraint ck_parental_consent_expiry check (expires_at is null or expires_at > granted_at)
);
create unique index ux_parental_consent_active
  on parental_consent (child_user_id, scope)
  where revoked_at is null;
create index ix_parental_consent_expiring on parental_consent (expires_at)
  where revoked_at is null and expires_at is not null;

comment on table parental_consent is
  'COPPA 16 CFR 312.5. consent_text_hash pins the exact disclosure the guardian saw, so a later text change does not retro-justify collection.';

-- Teen self-consent / assent record for 13+ accounts.
create table consent_record (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  user_id       uuid not null references app_user(id) on delete cascade,
  document_kind text not null,
  document_version text not null,
  document_hash bytea not null,
  accepted_at   timestamptz not null default now(),
  ip_hash       bytea,
  constraint ck_consent_record_kind check (document_kind in
    ('terms','privacy','parents_bill_of_rights','community_guidelines','sms_terms','research_participation'))
);
create index ix_consent_record_user on consent_record (user_id, document_kind);

-- ---------------------------------------------------------------------
-- Capability gate. One row per youth/child account, maintained by the
-- Identity module whenever consent or age changes. The application reads
-- this instead of recomputing consent logic in twelve places.
-- ---------------------------------------------------------------------
create table youth_capability (
  user_id                uuid primary key references app_user(id) on delete cascade,
  tenant_id              uuid not null references platform.tenant(id) on delete cascade,
  is_under_13            boolean not null,
  has_account_consent    boolean not null default false,
  can_self_enroll        boolean not null default false,
  can_post_in_community  boolean not null default false,
  can_upload_media       boolean not null default false,
  can_publish_showcase   boolean not null default false,
  can_receive_sms        boolean not null default false,
  can_be_messaged_by_org boolean not null default false,
  recomputed_at          timestamptz not null default now(),
  -- Under-13 accounts may never post, publish or receive SMS, whatever a
  -- consent row says. Belt and braces with the application policy.
  constraint ck_youth_capability_under13
    check (not is_under_13 or (not can_post_in_community
                               and not can_publish_showcase
                               and not can_receive_sms))
);

-- Enforce: no active child account without an unrevoked 'account' consent.
create or replace function identity.enforce_child_consent() returns trigger
  language plpgsql as $fn$
begin
  if new.account_kind = 'child' and new.status = 'active' then
    if not exists (
      select 1 from identity.parental_consent pc
      where pc.child_user_id = new.id
        and pc.scope = 'account'
        and pc.revoked_at is null
        and (pc.expires_at is null or pc.expires_at > now())
    ) then
      raise exception 'child account % cannot be active without verifiable parental consent', new.id
        using errcode = '23514';
    end if;
  end if;
  return new;
end
$fn$;
create constraint trigger app_user_child_consent
  after insert or update on app_user
  deferrable initially deferred
  for each row execute function identity.enforce_child_consent();

-- ---------------------------------------------------------------------
-- Restricted contacts: custody orders, safety plans, prior reports.
-- Blocks visibility and all communication in both directions.
-- ---------------------------------------------------------------------
create table restricted_contact (
  id              uuid primary key,
  tenant_id       uuid not null references platform.tenant(id) on delete cascade,
  protected_user_id uuid not null references app_user(id) on delete cascade,
  restricted_user_id uuid references app_user(id) on delete cascade,
  restricted_org_id uuid,
  reason_kind     text not null,
  note            text,
  created_by      uuid not null references app_user(id),
  created_at      timestamptz not null default now(),
  expires_at      timestamptz,
  constraint ck_restricted_contact_target
    check ((restricted_user_id is not null) <> (restricted_org_id is not null)),
  constraint ck_restricted_contact_self
    check (restricted_user_id is null or restricted_user_id <> protected_user_id),
  constraint ck_restricted_contact_reason check (reason_kind in
    ('custody_order','safety_plan','user_block','moderation_action','guardian_request'))
);
create index ix_restricted_contact_protected on restricted_contact (protected_user_id);
create index ix_restricted_contact_restricted on restricted_contact (restricted_user_id)
  where restricted_user_id is not null;

-- ---------------------------------------------------------------------
-- Who can see a youth's record, and why. Written by Enrollment and
-- Community; read by the authorisation layer. This is the "need to know"
-- table that stops a provider browsing youth it never served.
-- ---------------------------------------------------------------------
create table youth_access_grant (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  youth_user_id uuid not null references app_user(id) on delete cascade,
  org_id        uuid not null,
  basis         text not null,
  basis_ref_id  uuid,
  fields        text[] not null default '{}',
  starts_at     timestamptz not null default now(),
  ends_at       timestamptz,
  created_at    timestamptz not null default now(),
  constraint ck_youth_access_basis check (basis in
    ('application','enrollment','waitlist','cohort_membership','gig_assignment','district_roster','guardian_grant')),
  constraint ck_youth_access_window check (ends_at is null or ends_at > starts_at)
);
create index ix_youth_access_lookup
  on youth_access_grant (tenant_id, org_id, youth_user_id, ends_at);
create index ix_youth_access_youth on youth_access_grant (youth_user_id);

-- ---------------------------------------------------------------------
-- Requests about a person's own data (D163). A copy ('export') is made at
-- once, from every module, and kept here for its requester for a few days;
-- a correction ('correct') says what's wrong, and the county's organisers
-- answer it by due_at. A verified guardian asks for a child profile's.
-- Asking needs a recent sign-in, which is the verification: verified_at is
-- when it was asked, and due_at is 30 days on.
-- A deletion ('delete', D164) is carried out by the worker at due_at, 14 days
-- on, unless withdrawn; held_for names what it waits on (a safety matter, a
-- household someone else is enrolled from, child profiles, an organisation's
-- last admin), and it's tried again each day until nothing holds it.
-- ---------------------------------------------------------------------
create table subject_request (
  id                   uuid primary key,
  tenant_id            uuid not null references platform.tenant(id) on delete cascade,
  subject_user_id      uuid not null references app_user(id) on delete cascade,
  requested_by_user_id uuid not null references app_user(id) on delete cascade,
  kind                 text not null,
  state                text not null default 'received',
  details              text,
  verified_at          timestamptz not null,
  due_at               timestamptz not null,
  handled_by           uuid references app_user(id) on delete set null,
  closed_at            timestamptz,
  note                 text,
  artifact             bytea,
  artifact_expires_at  timestamptz,
  held_for             text[],
  created_at           timestamptz not null default now(),
  constraint ck_subject_request_kind check (kind in ('export','correct','delete')),
  constraint ck_subject_request_state check (state in
    ('received','in_progress','completed','rejected','withdrawn')),
  constraint ck_subject_request_closed check
    ((state in ('completed','rejected','withdrawn')) = (closed_at is not null)),
  constraint ck_subject_request_details check (case when kind = 'correct'
    then details is not null and char_length(details) between 10 and 2000 else details is null end),
  constraint ck_subject_request_note check (note is null or char_length(note) between 1 and 1000),
  constraint ck_subject_request_rejected check (state <> 'rejected' or note is not null),
  constraint ck_subject_request_artifact check (artifact is null
    or (kind = 'export' and state = 'completed' and artifact_expires_at is not null)),
  constraint ck_subject_request_due check (due_at > verified_at),
  constraint ck_subject_request_held check (held_for is null or kind = 'delete')
);
create index ix_subject_request_open on subject_request (tenant_id, due_at)
  where state in ('received','in_progress');
create index ix_subject_request_requester on subject_request (requested_by_user_id, created_at desc);
create index ix_subject_request_subject on subject_request (subject_user_id, kind, created_at desc);

comment on table youth_access_grant is
  'Access to a youth record is time-boxed and reason-bearing. ends_at is set to enrollment end + grace (default 180d, per tenant retention policy), after which the provider sees only suppressed aggregates.';

-- ---------------------------------------------------------------------
-- db/schema/30-directory.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 30 :: directory
-- Provider organisations, vetting workflow, sites, staff, clearances.
-- =====================================================================
set search_path = directory, public;

create table organisation (
  id                uuid primary key,
  tenant_id         uuid not null references platform.tenant(id) on delete restrict,
  legal_name        text not null,
  display_name      text not null,
  slug              citext not null,
  status            text not null default 'applied',
  org_kind          text not null,
  ein_enc           bytea,
  ein_blind_index   bytea,
  website_url       text,
  mission           text,
  logo_media_id     uuid references platform.media_object(id),
  primary_contact_user_id uuid references identity.app_user(id),
  public_email       citext,
  public_phone       text,
  languages_served   text[] not null default '{}',
  submitted_at      timestamptz,
  reviewed_at       timestamptz,
  reviewed_by       uuid references identity.app_user(id),
  review_note       text,
  approved_at       timestamptz,
  suspended_at      timestamptz,
  suspension_reason text,
  insurance_expires_on date,
  created_at        timestamptz not null default now(),
  updated_at        timestamptz not null default now(),
  constraint ux_organisation_slug unique (tenant_id, slug),
  constraint ck_organisation_status check (status in
    ('draft','applied','under_review','changes_requested','approved','suspended','withdrawn','rejected')),
  constraint ck_organisation_kind check (org_kind in
    ('nonprofit','public_agency','school','library','faith_based','business','higher_ed','informal_group')),
  constraint ck_organisation_approved check ((status = 'approved') = (approved_at is not null)),
  constraint ck_organisation_suspended
    check (status <> 'suspended' or (suspended_at is not null and suspension_reason is not null)),
  constraint ck_organisation_url check (website_url is null or website_url ~* '^https?://')
);
create index ix_organisation_tenant_status on organisation (tenant_id, status);
create index ix_organisation_review_queue on organisation (tenant_id, submitted_at)
  where status in ('applied','under_review','changes_requested');
create index ix_organisation_name_trgm on organisation using gin (display_name gin_trgm_ops);
create trigger organisation_touch before update on organisation
  for each row execute function platform.touch_updated_at();

create table organisation_vetting_event (
  id         uuid primary key,
  tenant_id  uuid not null references platform.tenant(id) on delete cascade,
  org_id     uuid not null references organisation(id) on delete cascade,
  from_status text,
  to_status   text not null,
  actor_id    uuid references identity.app_user(id),
  note        text,
  checklist   jsonb not null default '{}'::jsonb,
  occurred_at timestamptz not null default now()
);
create index ix_org_vetting_org on organisation_vetting_event (org_id, occurred_at desc);
create trigger organisation_vetting_append_only
  before update or delete on organisation_vetting_event
  for each statement execute function platform.deny_write();

create table organisation_document (
  id           uuid primary key,
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  org_id       uuid not null references organisation(id) on delete cascade,
  doc_kind     text not null,
  media_id     uuid not null references platform.media_object(id),
  issued_on    date,
  expires_on   date,
  verified_at  timestamptz,
  verified_by  uuid references identity.app_user(id),
  created_at   timestamptz not null default now(),
  constraint ck_org_document_kind check (doc_kind in
    ('insurance_certificate','irs_determination','licence','dpa','w9','safety_policy','other')),
  constraint ck_org_document_dates check (expires_on is null or issued_on is null or expires_on > issued_on)
);
create index ix_org_document_expiry on organisation_document (tenant_id, expires_on)
  where expires_on is not null;

create table site (
  id               uuid primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete restrict,
  org_id           uuid not null references organisation(id) on delete cascade,
  name             text not null,
  address_line1    text,
  address_line2    text,
  locality         text,
  region_code      text,
  postal_code      text,
  country_code     char(2) not null default 'US',
  location         geography(Point, 4326),
  geocode_accuracy text,
  neighbourhood_id uuid references platform.neighbourhood(id),
  nearest_school_id uuid references platform.school(id),
  is_address_public boolean not null default true,
  entrance_note    text,
  transit_note     text,
  parking_note     text,
  is_wheelchair_accessible boolean,
  has_accessible_restroom  boolean,
  has_elevator     boolean,
  has_quiet_space  boolean,
  is_active        boolean not null default true,
  created_at       timestamptz not null default now(),
  updated_at       timestamptz not null default now(),
  constraint ck_site_geocode check (geocode_accuracy is null or geocode_accuracy in
    ('rooftop','parcel','interpolated','street','locality','manual')),
  constraint ck_site_country check (country_code ~ '^[A-Z]{2}$'),
  -- A non-public address must still be geocoded for distance search, but the
  -- API serialiser only emits the neighbourhood when is_address_public = false.
  constraint ck_site_private_needs_hood
    check (is_address_public or neighbourhood_id is not null)
);
create index ix_site_location on site using gist (location) where is_active;
create index ix_site_org on site (org_id) where is_active;
create index ix_site_hood on site (tenant_id, neighbourhood_id) where is_active;
create trigger site_touch before update on site
  for each row execute function platform.touch_updated_at();

create table site_hours (
  site_id     uuid not null references site(id) on delete cascade,
  day_of_week smallint not null,
  opens_at    time not null,
  closes_at   time not null,
  season      text not null default 'all_year',
  constraint pk_site_hours primary key (site_id, day_of_week, season, opens_at),
  constraint ck_site_hours_dow check (day_of_week between 0 and 6),
  constraint ck_site_hours_order check (closes_at > opens_at),
  constraint ck_site_hours_season check (season in ('all_year','school_year','summer','winter_break'))
);

-- ---------------------------------------------------------------------
-- Staff. Roles are per-organisation; a person can be staff at two orgs
-- and a mentor at a third.
-- ---------------------------------------------------------------------
create table org_membership (
  id           uuid primary key,
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  org_id       uuid not null references organisation(id) on delete cascade,
  user_id      uuid not null references identity.app_user(id) on delete cascade,
  org_role     text not null,
  title        text,
  status       text not null default 'invited',
  invited_by   uuid references identity.app_user(id),
  invited_at   timestamptz not null default now(),
  joined_at    timestamptz,
  ended_at     timestamptz,
  ended_reason text,
  constraint ck_org_membership_role check (org_role in ('owner','admin','staff','mentor','viewer')),
  constraint ck_org_membership_status check (status in ('invited','active','suspended','ended','declined')),
  constraint ck_org_membership_active check ((status = 'active') = (joined_at is not null and ended_at is null))
);
create unique index ux_org_membership_active on org_membership (org_id, user_id)
  where status in ('invited','active','suspended');
create index ix_org_membership_user on org_membership (user_id) where status = 'active';
-- Every organisation must keep at least one owner; enforced in the module.
create unique index ux_org_membership_owner_unique on org_membership (org_id, user_id)
  where org_role = 'owner' and status = 'active';

create table site_assignment (
  org_membership_id uuid not null references org_membership(id) on delete cascade,
  site_id           uuid not null references site(id) on delete cascade,
  constraint pk_site_assignment primary key (org_membership_id, site_id)
);

-- ---------------------------------------------------------------------
-- Clearances. STATUS AND EXPIRY ONLY. There is deliberately no column
-- that could hold a background-check report, a disposition, a case
-- number or a narrative, and no media_id. Do not add one.
-- ---------------------------------------------------------------------
create table staff_clearance (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  user_id       uuid not null references identity.app_user(id) on delete cascade,
  org_id        uuid references organisation(id) on delete cascade,
  clearance_kind text not null,
  status        text not null,
  vendor        text,
  vendor_ref_hash bytea,
  completed_on  date,
  expires_on    date,
  recorded_by   uuid references identity.app_user(id),
  recorded_at   timestamptz not null default now(),
  -- The expiry the last "expiring soon" notice was sent for (D98): a new expiry is noticed again.
  expiry_notice_for date,
  constraint ck_staff_clearance_kind check (clearance_kind in
    ('background_check','fingerprint','child_abuse_registry','sex_offender_registry',
     'mandated_reporter_training','safeguarding_training','cpr_first_aid','driving_record')),
  constraint ck_staff_clearance_status check (status in
    ('not_started','pending','cleared','conditional','not_cleared','expired','withdrawn')),
  constraint ck_staff_clearance_cleared_dates
    check (status <> 'cleared' or completed_on is not null)
);
create unique index ux_staff_clearance_current
  on staff_clearance (user_id, coalesce(org_id, '00000000-0000-0000-0000-000000000000'::uuid), clearance_kind);
create index ix_staff_clearance_expiry on staff_clearance (tenant_id, expires_on)
  where status in ('cleared','conditional');

comment on table staff_clearance is
  'Clearance STATUS and EXPIRY only. Storing the underlying report, disposition or case detail in this system is out of scope by design and prohibited by the data policy.';

-- ---------------------------------------------------------------------
-- db/schema/40-opportunity.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 40 :: opportunity
-- Listings (programs, events, jobs, resources), schedules, occurrences,
-- collections, neighbourhood pages, saved items, search read model,
-- zero-result logging for unmet-demand analysis.
-- =====================================================================
set search_path = opportunity, public;

-- ---------------------------------------------------------------------
-- Listing: the one aggregate four public things share. `kind` discriminates;
-- CHECK constraints keep each kind's required fields honest.
-- ---------------------------------------------------------------------
create table listing (
  id                 uuid primary key,
  tenant_id          uuid not null references platform.tenant(id) on delete restrict,
  org_id             uuid not null references directory.organisation(id) on delete cascade,
  kind               text not null,
  slug               citext not null,
  title              text not null,
  summary            text not null,
  description        text,
  primary_language   text not null default 'en',
  status             text not null default 'draft',

  -- audience
  age_min            smallint,
  age_max            smallint,
  age_range          int4range generated always as
                       (int4range(age_min::int, age_max::int, '[]')) stored,
  grade_min          smallint,
  grade_max          smallint,
  grade_range        int4range generated always as
                       (int4range(grade_min::int, grade_max::int, '[]')) stored,
  audience_note      text,

  -- delivery
  modality           text not null default 'in_person',
  virtual_url        text,
  is_drop_in         boolean not null default false,
  meals_provided     boolean not null default false,
  transport_provided boolean not null default false,
  transport_note     text,

  -- cost
  cost_model         text not null default 'free',
  cost_cents_min     int,
  cost_cents_max     int,
  is_free            boolean generated always as (cost_model = 'free') stored,
  sliding_scale_note text,

  -- registration
  registration_mode  text not null default 'external',
  external_url       text,
  external_url_state text not null default 'unchecked',
  external_url_checked_at timestamptz,
  capacity_total     int,
  waitlist_enabled   boolean not null default false,

  -- publication workflow
  submitted_at       timestamptz,
  submitted_by       uuid references identity.app_user(id),
  reviewed_at        timestamptz,
  reviewed_by        uuid references identity.app_user(id),
  review_note        text,
  published_at       timestamptz,
  unpublished_at     timestamptz,
  -- Scheduled publication: an approved listing appears in search from publish_at and
  -- comes down at expires_at. A projection job is queued for each moment.
  publish_at         timestamptz,
  expires_at         timestamptz,

  -- provenance
  source             text not null default 'manual',
  source_record_id   text,
  cloned_from_id     uuid references listing(id),
  season_label       text,

  hero_media_id      uuid references platform.media_object(id),
  contact_email      citext,
  contact_phone      text,
  accessibility_note text,

  created_at         timestamptz not null default now(),
  updated_at         timestamptz not null default now(),
  created_by         uuid references identity.app_user(id),

  constraint ux_listing_slug unique (tenant_id, slug),
  constraint ck_listing_kind check (kind in ('program','event','job','resource')),
  constraint ck_listing_status check (status in
    ('draft','pending_review','changes_requested','published','unpublished','rejected','archived')),
  constraint ck_listing_modality check (modality in ('in_person','virtual','hybrid')),
  constraint ck_listing_cost_model check (cost_model in ('free','fixed','sliding_scale','varies','stipend_paid')),
  constraint ck_listing_registration_mode check (registration_mode in ('none','external','builtin','waitlist_only')),
  constraint ck_listing_url_state check (external_url_state in ('unchecked','ok','redirect','broken','blocked')),
  constraint ck_listing_source check (source in ('manual','csv_import','hsds_import','api','district_feed')),

  constraint ck_listing_ages check (age_min is null or age_max is null or age_min <= age_max),
  constraint ck_listing_age_bounds check ((age_min is null or age_min between 0 and 30)
                                      and (age_max is null or age_max between 0 and 30)),
  constraint ck_listing_grades check (grade_min is null or grade_max is null or grade_min <= grade_max),
  constraint ck_listing_grade_bounds check ((grade_min is null or grade_min between -1 and 12)
                                        and (grade_max is null or grade_max between -1 and 12)),
  constraint ck_listing_cost check (
    case cost_model
      when 'free' then cost_cents_min is null and cost_cents_max is null
      when 'fixed' then cost_cents_min is not null and cost_cents_max is null
      when 'sliding_scale' then cost_cents_min is not null and cost_cents_max is not null
                               and cost_cents_max >= cost_cents_min
      else true
    end),
  constraint ck_listing_external_url check (
    registration_mode <> 'external' or (external_url is not null and external_url ~* '^https?://')),
  constraint ck_listing_virtual_url check (
    modality = 'in_person' or virtual_url is null or virtual_url ~* '^https?://'),
  constraint ck_listing_capacity check (capacity_total is null or capacity_total > 0),
  constraint ck_listing_builtin_capacity check (
    registration_mode <> 'builtin' or capacity_total is not null),
  constraint ck_listing_published check ((status = 'published') = (published_at is not null)),
  constraint ck_listing_schedule check (publish_at is null or expires_at is null or expires_at > publish_at),
  constraint ck_listing_job_is_paid check (kind <> 'job' or cost_model in ('stipend_paid','free')),
  constraint ck_listing_resource_dropin check (kind <> 'resource' or registration_mode = 'none')
);
create index ix_listing_org_status on listing (org_id, status);
create index ix_listing_review_queue on listing (tenant_id, submitted_at)
  where status in ('pending_review','changes_requested');
create index ix_listing_published on listing (tenant_id, published_at desc) where status = 'published';
create index ix_listing_expiring on listing (expires_at) where status = 'published' and expires_at is not null;
-- An import is idempotent: a row's external id names one listing per organisation and source.
create unique index ux_listing_source_record on listing (org_id, source, source_record_id)
  where source_record_id is not null;
create index ix_listing_url_recheck on listing (external_url_checked_at)
  where registration_mode = 'external' and status = 'published';
create trigger listing_touch before update on listing
  for each row execute function platform.touch_updated_at();

-- What a listing said when it was submitted and when an organiser reviewed it (D15), so a
-- resubmission or a live edit is shown as a diff against what was last approved. The
-- snapshot is the editor's form as JSON. Never edited; removed with its listing.
create table listing_revision (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  listing_id  uuid not null references listing(id) on delete cascade,
  kind        text not null,
  status      text not null,
  snapshot    jsonb not null,
  created_at  timestamptz not null default now(),
  created_by  uuid references identity.app_user(id),
  constraint ck_listing_revision_kind check (kind in ('submitted','reviewed'))
);
create index ix_listing_revision_listing on listing_revision (listing_id, created_at desc);
create trigger listing_revision_no_update before update on listing_revision
  for each statement execute function platform.deny_write();

-- D101: an edit to what a published listing says waits here for an organiser, while families
-- keep seeing what was approved. One per listing, the form as the provider last saved it.
-- holds_schedule: the dates and times couldn't go live on their own (with the approved wording
-- they didn't make a valid listing), so this edit carries them too.
create table listing_pending_edit (
  listing_id     uuid primary key references listing(id) on delete cascade,
  tenant_id      uuid not null references platform.tenant(id) on delete cascade,
  snapshot       jsonb not null,
  holds_schedule boolean not null default false,
  state          text not null default 'waiting',
  saved_at       timestamptz not null default now(),
  saved_by       uuid references identity.app_user(id),
  review_note    text,
  reviewed_at    timestamptz,
  reviewed_by    uuid references identity.app_user(id),
  constraint ck_listing_pending_edit_state check (state in ('waiting','returned')),
  constraint ck_listing_pending_edit_returned check (state <> 'returned' or (review_note is not null and reviewed_at is not null))
);
create index ix_listing_pending_edit_waiting on listing_pending_edit (saved_at) where state = 'waiting';

create table listing_translation (
  listing_id   uuid not null references listing(id) on delete cascade,
  locale       text not null,
  title        text not null,
  summary      text not null,
  description  text,
  translation_source text not null default 'human',
  translated_at timestamptz not null default now(),
  translated_by uuid references identity.app_user(id),
  reviewed_at  timestamptz,
  constraint pk_listing_translation primary key (listing_id, locale),
  constraint ck_listing_translation_source check (translation_source in ('human','machine','machine_reviewed'))
);

create table listing_term (
  listing_id uuid not null references listing(id) on delete cascade,
  term_id    uuid not null references platform.taxonomy_term(id) on delete restrict,
  is_primary boolean not null default false,
  constraint pk_listing_term primary key (listing_id, term_id)
);
create index ix_listing_term_term on listing_term (term_id);
create unique index ux_listing_term_primary on listing_term (listing_id) where is_primary;

create table listing_site (
  listing_id uuid not null references listing(id) on delete cascade,
  site_id    uuid not null references directory.site(id) on delete restrict,
  constraint pk_listing_site primary key (listing_id, site_id)
);
create index ix_listing_site_site on listing_site (site_id);

create table listing_language (
  listing_id    uuid not null references listing(id) on delete cascade,
  language_code text not null,
  is_instruction boolean not null default true,
  constraint pk_listing_language primary key (listing_id, language_code)
);

create table listing_accommodation (
  listing_id uuid not null references listing(id) on delete cascade,
  term_id    uuid not null references platform.taxonomy_term(id) on delete restrict,
  note       text,
  constraint pk_listing_accommodation primary key (listing_id, term_id)
);

create table listing_media (
  id         uuid primary key,
  listing_id uuid not null references listing(id) on delete cascade,
  media_id   uuid not null references platform.media_object(id) on delete restrict,
  alt_text   text not null,
  sort_order smallint not null default 0,
  -- D105: a picture added to a published listing waits, with the listing's pending edit, until
  -- an organiser approves it; families see only live ones. Anywhere else a picture is live and
  -- reviewed with the listing.
  state      text not null default 'live',
  constraint ux_listing_media unique (listing_id, media_id),
  constraint ck_listing_media_alt check (length(btrim(alt_text)) > 0),
  constraint ck_listing_media_state check (state in ('live','waiting'))
);

comment on column listing_media.alt_text is
  'NOT NULL and non-empty: WCAG 2.2 AA 1.1.1 is enforced by the schema, not by reviewer diligence.';

-- ---------------------------------------------------------------------
-- Schedules. A session is a rule (RFC 5545 RRULE); occurrences are
-- materialised ahead by a job so that date filtering is a simple
-- indexed range predicate rather than recurrence expansion at query time.
-- ---------------------------------------------------------------------
create table listing_session (
  id              uuid primary key,
  tenant_id       uuid not null references platform.tenant(id) on delete cascade,
  listing_id      uuid not null references listing(id) on delete cascade,
  site_id         uuid references directory.site(id) on delete restrict,
  label           text,
  timezone        text not null,
  starts_on       date not null,
  ends_on         date,
  start_time      time,
  end_time        time,
  rrule           text,
  exdates         date[] not null default '{}',
  is_all_day      boolean not null default false,
  is_cancelled    boolean not null default false,
  expanded_through date,
  constraint ck_listing_session_dates check (ends_on is null or ends_on >= starts_on),
  constraint ck_listing_session_times
    check (is_all_day or (start_time is not null and end_time is not null and end_time > start_time)),
  constraint ck_listing_session_rrule check (rrule is null or rrule ~ '^(RRULE:)?FREQ=')
);
create index ix_listing_session_listing on listing_session (listing_id) where not is_cancelled;
-- No time-dependent predicate: now() is STABLE, which an index predicate forbids,
-- and the date comparison would depend on the session's TimeZone. The expansion
-- job filters on ends_on at run time; the index only has to find work quickly.
create index ix_listing_session_expand on listing_session (expanded_through, ends_on)
  where not is_cancelled;

create table listing_occurrence (
  id          bigint generated always as identity primary key,
  tenant_id   uuid not null,
  listing_id  uuid not null references listing(id) on delete cascade,
  session_id  uuid not null references listing_session(id) on delete cascade,
  site_id     uuid,
  starts_at   timestamptz not null,
  ends_at     timestamptz not null,
  day_of_week smallint not null,
  is_cancelled boolean not null default false,
  constraint ux_listing_occurrence unique (session_id, starts_at),
  constraint ck_listing_occurrence_order check (ends_at > starts_at)
);
create index ix_listing_occurrence_window
  on listing_occurrence (tenant_id, starts_at) where not is_cancelled;
create index ix_listing_occurrence_listing
  on listing_occurrence (listing_id, starts_at) where not is_cancelled;

comment on column listing_occurrence.day_of_week is
  '0=Sunday. Written by the expansion job using the session timezone, not derived from starts_at: extract(isodow from timestamptz) is STABLE (TimeZone-dependent) and cannot back a generated column, and a UTC-derived value would be wrong for late-evening sessions.';

create table listing_deadline (
  id          uuid primary key,
  listing_id  uuid not null references listing(id) on delete cascade,
  deadline_kind text not null,
  due_at      timestamptz not null,
  label       text,
  constraint ck_listing_deadline_kind check (deadline_kind in
    ('application','registration','audition','early_bird','scholarship','document_submission'))
);
create index ix_listing_deadline_due on listing_deadline (due_at);

-- ---------------------------------------------------------------------
-- Curation
-- ---------------------------------------------------------------------
create table collection (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  slug          citext not null,
  title         text not null,
  description   text,
  hero_media_id uuid references platform.media_object(id),
  -- What the hero image shows, for anyone who can't see it (D103); in the collection's own language.
  hero_alt      text,
  curator_user_id uuid references identity.app_user(id),
  status        text not null default 'draft',
  starts_on     date,
  ends_on       date,
  is_featured   boolean not null default false,
  sort_order    smallint not null default 0,
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  constraint ux_collection_slug unique (tenant_id, slug),
  constraint ck_collection_status check (status in ('draft','published','archived')),
  constraint ck_collection_dates check (ends_on is null or starts_on is null or ends_on >= starts_on),
  constraint ck_collection_hero_alt check (hero_media_id is null or length(btrim(hero_alt)) > 0)
);
create index ix_collection_featured on collection (tenant_id, sort_order)
  where status = 'published' and is_featured;

create table collection_item (
  collection_id uuid not null references collection(id) on delete cascade,
  listing_id    uuid not null references listing(id) on delete cascade,
  sort_order    smallint not null default 0,
  curator_note  text,
  constraint pk_collection_item primary key (collection_id, listing_id)
);

create table collection_translation (
  collection_id uuid not null references collection(id) on delete cascade,
  locale        text not null,
  title         text not null,
  description   text,
  hero_alt      text,
  constraint pk_collection_translation primary key (collection_id, locale)
);

create table neighbourhood_page (
  id               uuid primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete cascade,
  neighbourhood_id uuid not null references platform.neighbourhood(id) on delete cascade,
  status           text not null default 'draft',
  hero_media_id    uuid references platform.media_object(id),
  -- What the hero image shows, by locale (D103); English is required with an image, as a page's
  -- English blocks are required to publish it.
  hero_alt         jsonb not null default '{}'::jsonb,
  organiser_user_id uuid references identity.app_user(id),
  updated_at       timestamptz not null default now(),
  constraint ux_neighbourhood_page unique (neighbourhood_id),
  constraint ck_neighbourhood_page_status check (status in ('draft','published','archived')),
  constraint ck_neighbourhood_page_hero_alt check (jsonb_typeof(hero_alt) = 'object'
    and (hero_media_id is null or length(btrim(hero_alt->>'en')) > 0))
);

create table neighbourhood_page_block (
  id       uuid primary key,
  page_id  uuid not null references neighbourhood_page(id) on delete cascade,
  locale   text not null,
  block_kind text not null,
  sort_order smallint not null default 0,
  heading  text,
  body_md  text,
  payload  jsonb not null default '{}'::jsonb,
  constraint ck_nhp_block_kind check (block_kind in
    ('rich_text','collection','listing_list','contact_list','map','faq','transit'))
);
create index ix_nhp_block_page on neighbourhood_page_block (page_id, locale, sort_order);

-- ---------------------------------------------------------------------
-- Youth-owned signals
-- ---------------------------------------------------------------------
create table saved_item (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  listing_id  uuid not null references listing(id) on delete cascade,
  note        text,
  saved_at    timestamptz not null default now(),
  constraint ux_saved_item unique (user_id, listing_id)
);
create index ix_saved_item_listing on saved_item (listing_id);

create table listing_reminder (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  listing_id  uuid not null references listing(id) on delete cascade,
  anchor      text not null,
  lead_minutes int not null default 1440,
  remind_at   timestamptz not null,
  sent_at     timestamptz,
  constraint ck_listing_reminder_anchor check (anchor in ('deadline','first_session','next_session','custom')),
  constraint ck_listing_reminder_lead check (lead_minutes between 0 and 43200)
);
create index ix_listing_reminder_due on listing_reminder (remind_at) where sent_at is null;

create table user_interest (
  user_id    uuid not null references identity.app_user(id) on delete cascade,
  term_id    uuid not null references platform.taxonomy_term(id) on delete cascade,
  weight     smallint not null default 1,
  declared_at timestamptz not null default now(),
  constraint pk_user_interest primary key (user_id, term_id),
  constraint ck_user_interest_weight check (weight between 1 and 5)
);

create table user_search_preference (
  user_id          uuid primary key references identity.app_user(id) on delete cascade,
  tenant_id        uuid not null references platform.tenant(id) on delete cascade,
  anchor_kind      text not null default 'none',
  anchor_neighbourhood_id uuid references platform.neighbourhood(id),
  anchor_school_id uuid references platform.school(id),
  max_distance_m   int,
  preferred_languages text[] not null default '{}',
  needs_accommodation_terms uuid[] not null default '{}',
  low_bandwidth    boolean not null default false,
  updated_at       timestamptz not null default now(),
  constraint ck_usp_anchor check (anchor_kind in ('none','neighbourhood','school')),
  constraint ck_usp_anchor_ref check (
    case anchor_kind
      when 'neighbourhood' then anchor_neighbourhood_id is not null
      when 'school'        then anchor_school_id is not null
      else true
    end),
  constraint ck_usp_distance check (max_distance_m is null or max_distance_m between 100 and 80000)
);

comment on table user_search_preference is
  'The search anchor is a neighbourhood or a school, never a home address. A typed address is geocoded in-request and never persisted.';

-- ---------------------------------------------------------------------
-- Search telemetry. No user id, no raw query text: a normalised query
-- hash plus the filter set. Feeds unmet-demand analysis in G.
-- ---------------------------------------------------------------------
create table search_event (
  id            bigint generated always as identity,
  tenant_id     uuid not null,
  occurred_at   timestamptz not null default now(),
  query_hash    bytea,
  query_token_count smallint,
  filters       jsonb not null default '{}'::jsonb,
  neighbourhood_id uuid,
  result_count  int not null,
  had_zero_results boolean generated always as (result_count = 0) stored,
  surface       text not null default 'web',
  session_hash  bytea,
  locale        text,
  constraint pk_search_event primary key (id, occurred_at),
  constraint ck_search_event_surface check (surface in ('web','mobile','widget','api'))
) partition by range (occurred_at);
create table search_event_default partition of search_event default;

comment on table search_event is
  'Deliberately pseudonymous: session_hash is HMAC(session id, daily-rotating key) so same-session queries can be grouped for a day and never beyond.';

-- ---------------------------------------------------------------------
-- SEARCH READ MODEL
--
-- One row per (listing, site). Virtual-only listings get a single row
-- with site_id IS NULL, which is why the uniqueness is NULLS NOT DISTINCT.
--
-- `facets` folds every set/equality predicate into one text[] so that a
-- single GIN index serves category, interest, age, grade, language,
-- accommodation, day-of-week, modality, neighbourhood and the boolean
-- amenities. See docs/plan/03-indexing-and-query-plans.md.
--
-- Maintained by the projection job (outbox-driven), never by hand.
-- ---------------------------------------------------------------------
create table listing_search (
  id              uuid primary key,
  tenant_id       uuid not null,
  listing_id      uuid not null references listing(id) on delete cascade,
  site_id         uuid,
  org_id          uuid not null,
  -- Copied from listing.slug so a result card links to its page without a lookup.
  slug            citext not null,
  kind            text not null,
  is_published    boolean not null,
  -- One row per listing is primary: a search with no origin reads only those, so it needs
  -- no collapsing of sites and the browse order can stop after one page.
  is_primary      boolean not null default true,

  facets          text[] not null default '{}',

  age_range       int4range,
  grade_range     int4range,
  cost_cents      int not null default 0,
  is_free         boolean not null default true,
  modality        text not null,
  neighbourhood_id uuid,
  location        geography(Point, 4326),

  session_window  tstzrange,
  next_start_at   timestamptz,
  next_deadline_at timestamptz,
  is_drop_in      boolean not null default false,

  search_vector   tsvector not null default ''::tsvector,
  fuzzy_text      text not null default '',
  title           text not null,
  summary         text not null,
  -- The listing's main picture (D105), copied so a result card shows it without a lookup.
  hero_media_id   uuid,
  hero_alt        text,

  popularity      real not null default 0,
  published_at    timestamptz,
  projected_at    timestamptz not null default now(),

  constraint ux_listing_search_site unique nulls not distinct (listing_id, site_id),
  constraint ck_listing_search_cost check (cost_cents >= 0)
) with (fillfactor = 80,
        autovacuum_vacuum_scale_factor = 0.02,
        autovacuum_analyze_scale_factor = 0.01);

-- ---- the six indexes that carry the finder -------------------------
-- 1. every equality/set predicate, with tenant as a leading GIN key
create index ix_ls_facets on listing_search using gin (tenant_id, facets)
  where is_published;
-- 2. full-text
create index ix_ls_fts on listing_search using gin (tenant_id, search_vector)
  where is_published;
-- 3. typo tolerance over title + org name + category names
create index ix_ls_fuzzy on listing_search using gin (fuzzy_text gin_trgm_ops)
  where is_published;
-- 4. distance
create index ix_ls_geo on listing_search using gist (location)
  where is_published and location is not null;
-- 5. date-range overlap
create index ix_ls_window on listing_search using gist (tenant_id, session_window)
  where is_published;
-- 6. default browse order and keyset pagination, one row per listing
create index ix_ls_next_start on listing_search (tenant_id, next_start_at, listing_id)
  where is_published and is_primary;
-- maintenance helper: rows whose next_start_at has gone stale
create index ix_ls_stale on listing_search (next_start_at)
  where is_published and next_start_at is not null;
create index ix_ls_cost on listing_search (tenant_id, cost_cents)
  where is_published and not is_free;
-- Exactly one primary row per listing: a search with no origin reads only those.
create unique index ux_listing_search_primary on listing_search (listing_id) where is_primary;

-- Correlated columns the planner otherwise mis-estimates.
create statistics st_ls_kind_hood (dependencies, ndistinct)
  on tenant_id, kind, neighbourhood_id from listing_search;
alter table listing_search alter column facets set statistics 2000;

comment on column listing_search.facets is
  $$Token namespaces: kind:, cat:, int:, age:, grade:, lang:, accom:, dow:, mode:, hood:, org:, plus bare flags free, meals, transport, dropin, virtual_ok. Age and grade are enumerated per year (age:5 .. age:24) so containment becomes a cheap GIN lookup.$$;

-- ---------------------------------------------------------------------
-- db/schema/50-enrollment.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 50 :: enrollment
-- Reusable family profile, form definitions, applications, eligibility,
-- capacity and waitlists, waivers with e-signature, fees behind a
-- payment-provider interface.
--
-- No cardholder data is stored anywhere in this schema. We keep a
-- provider reference and a status, nothing else.
-- =====================================================================
set search_path = enrollment, public;

-- ---------------------------------------------------------------------
-- Family profile: entered once, reused across every provider. The
-- sharing is explicit and per-organisation (profile_share), so "one
-- application serves many programs" does not become "every provider
-- sees everything".
-- ---------------------------------------------------------------------
create table family_profile (
  id             uuid primary key,
  tenant_id      uuid not null references platform.tenant(id) on delete restrict,
  owner_user_id  uuid not null references identity.app_user(id) on delete cascade,
  household_size smallint,
  primary_language text,
  needs_interpreter boolean not null default false,
  created_at     timestamptz not null default now(),
  updated_at     timestamptz not null default now(),
  constraint ux_family_profile_owner unique (owner_user_id),
  constraint ck_family_household check (household_size is null or household_size between 1 and 30)
);
create trigger family_profile_touch before update on family_profile
  for each row execute function platform.touch_updated_at();

-- Encrypted columns are application AES-256-GCM; the *_enc suffix is the
-- contract the EF value converter and the audit interceptor both key off.
create table family_member (
  id               uuid primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete restrict,
  family_profile_id uuid not null references family_profile(id) on delete cascade,
  user_id          uuid references identity.app_user(id) on delete set null,
  member_role      text not null,
  first_name_enc   bytea not null,
  last_name_enc    bytea not null,
  preferred_name   text,
  date_of_birth_enc bytea,
  birth_month      date,
  grade            smallint,
  school_id        uuid references platform.school(id),
  neighbourhood_id uuid references platform.neighbourhood(id),
  pronouns         text,
  relationship_to_owner text,
  created_at       timestamptz not null default now(),
  updated_at       timestamptz not null default now(),
  constraint ck_family_member_role check (member_role in ('youth','child','guardian','emergency_contact')),
  constraint ck_family_member_grade check (grade is null or grade between -1 and 12),
  constraint ck_family_member_birth_month
    check (birth_month is null or birth_month = date_trunc('month', birth_month)),
  constraint ck_family_member_youth_needs_dob
    check (member_role not in ('youth','child') or date_of_birth_enc is not null)
);
create index ix_family_member_profile on family_member (family_profile_id);
create index ix_family_member_user on family_member (user_id) where user_id is not null;

-- Health / support information. Separate table so it can carry its own
-- retention policy, its own encryption key, and its own access grants.
create table family_member_support_need (
  id              uuid primary key,
  tenant_id       uuid not null references platform.tenant(id) on delete restrict,
  family_member_id uuid not null references family_member(id) on delete cascade,
  need_kind       text not null,
  detail_enc      bytea,
  share_with_providers boolean not null default false,
  created_at      timestamptz not null default now(),
  constraint ck_support_need_kind check (need_kind in
    ('allergy','medication','mobility','sensory','communication','dietary','medical_other','iep_504','none_disclosed'))
);
create index ix_support_need_member on family_member_support_need (family_member_id);

comment on table family_member_support_need is
  'Highest-sensitivity table in the system. Never included in any export, report, aggregate or de-identified dataset. Readable only by an org with an active enrollment and share_with_providers = true.';

-- What a district's roster filled in (D161): for each young person and field, the connection
-- whose value it is, that value, and what the family had before. When the district's data has to
-- go (its agreement lapses, an organiser removes it, the student stops appearing, the agreement
-- drops the field), the family's value is put back wherever the district's is still there; a value
-- the family has changed since is theirs and stays. No foreign key to integration: Enrollment
-- doesn't depend on it, and Integrations removes these through Enrollment's contract.
create table roster_fact (
  id               uuid primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete restrict,
  family_member_id uuid not null references family_member(id) on delete cascade,
  connection_id    uuid not null,
  field            text not null,
  applied_grade    smallint,
  previous_grade   smallint,
  applied_school_id uuid,
  previous_school_id uuid,
  applied_at       timestamptz not null default now(),
  constraint ux_roster_fact unique (family_member_id, field),
  constraint ck_roster_fact_field check (field in ('grade','school')),
  constraint ck_roster_fact_values check (
    (field = 'grade' and applied_grade is not null and applied_school_id is null and previous_school_id is null)
    or (field = 'school' and applied_school_id is not null and applied_grade is null and previous_grade is null))
);
create index ix_roster_fact_connection on roster_fact (connection_id, field);

create table family_contact (
  id               uuid primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete restrict,
  family_profile_id uuid not null references family_profile(id) on delete cascade,
  name_enc         bytea not null,
  relationship     text not null,
  phone_enc        bytea not null,
  phone_blind_index bytea,
  email_enc        bytea,
  is_emergency     boolean not null default true,
  can_pick_up      boolean not null default false,
  sort_order       smallint not null default 0
);
create index ix_family_contact_profile on family_contact (family_profile_id);

-- Explicit, revocable sharing of profile fields with one organisation (D44).
-- member_ids names the members it covers: applying for one child shares
-- that child, not their siblings. A member removed from the profile drops
-- out of every share at read time; the array is not rewritten.
create table profile_share (
  id               uuid primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete cascade,
  family_profile_id uuid not null references family_profile(id) on delete cascade,
  org_id           uuid not null references directory.organisation(id) on delete cascade,
  listing_id       uuid references opportunity.listing(id) on delete set null,
  member_ids       uuid[] not null,
  shared_fields    text[] not null,
  granted_by_user_id uuid not null references identity.app_user(id),
  granted_at       timestamptz not null default now(),
  expires_at       timestamptz,
  revoked_at       timestamptz,
  constraint ck_profile_share_fields check (cardinality(shared_fields) > 0),
  constraint ck_profile_share_known_fields check (shared_fields <@ array[
    'household','member_names','member_birth_dates','member_grade','member_pronouns',
    'contacts','support_needs']::text[]),
  constraint ck_profile_share_members check (cardinality(member_ids) > 0),
  constraint ck_profile_share_expiry check (expires_at is null or expires_at > granted_at)
);
create unique index ux_profile_share_active
  on profile_share (family_profile_id, org_id, coalesce(listing_id, '00000000-0000-0000-0000-000000000000'::uuid))
  where revoked_at is null;
-- An organisation's inbox of shares: the live ones, newest first.
create index ix_profile_share_org_live
  on profile_share (org_id, granted_at desc)
  where revoked_at is null;

-- ---------------------------------------------------------------------
-- Form definitions. jsonb is correct here: the shape is genuinely
-- provider-authored. Answers are stored BOTH as a jsonb snapshot (for
-- fidelity and dispute) and as normalised rows (for reporting).
-- ---------------------------------------------------------------------
create table form_definition (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  org_id      uuid references directory.organisation(id) on delete cascade,
  name        text not null,
  version     int not null default 1,
  status      text not null default 'draft',
  schema_json jsonb not null,
  schema_hash bytea not null,
  created_by  uuid references identity.app_user(id),
  created_at  timestamptz not null default now(),
  published_at timestamptz,
  constraint ux_form_definition_version unique (tenant_id, org_id, name, version),
  constraint ck_form_definition_status check (status in ('draft','published','retired')),
  constraint ck_form_definition_schema check (jsonb_typeof(schema_json -> 'questions') = 'array')
);

create table listing_form (
  listing_id         uuid not null references opportunity.listing(id) on delete cascade,
  form_definition_id uuid not null references form_definition(id) on delete restrict,
  constraint pk_listing_form primary key (listing_id)
);

-- ---------------------------------------------------------------------
-- Eligibility rules. Declarative so they can be shown to a family
-- before they apply ("you must live in the district") and evaluated
-- server-side without provider-written code.
-- ---------------------------------------------------------------------
create table eligibility_rule (
  id         uuid primary key,
  tenant_id  uuid not null references platform.tenant(id) on delete cascade,
  listing_id uuid not null references opportunity.listing(id) on delete cascade,
  rule_kind  text not null,
  config     jsonb not null default '{}'::jsonb,
  is_hard    boolean not null default true,
  message_key text,
  sort_order smallint not null default 0,
  constraint ck_eligibility_rule_kind check (rule_kind in
    ('age_at_start','grade_range','neighbourhood_in','school_in','district_resident',
     'prior_enrollment','badge_required','playlist_completed','guardian_consent','capacity_priority'))
);
create index ix_eligibility_rule_listing on eligibility_rule (listing_id, sort_order);

-- ---------------------------------------------------------------------
-- Capacity. A dedicated counter row per listing (and per session group
-- where a listing has distinct cohorts) taken under FOR UPDATE, so
-- "last seat" and waitlist ordering are correct without SERIALIZABLE.
-- ---------------------------------------------------------------------
create table seat_pool (
  id              uuid primary key,
  tenant_id       uuid not null references platform.tenant(id) on delete cascade,
  listing_id      uuid not null references opportunity.listing(id) on delete cascade,
  label           text not null default 'default',
  capacity        int not null,
  seats_taken     int not null default 0,
  waitlist_capacity int,
  waitlist_taken  int not null default 0,
  next_waitlist_position int not null default 1,
  constraint ux_seat_pool unique (listing_id, label),
  constraint ck_seat_pool_capacity check (capacity > 0),
  constraint ck_seat_pool_taken check (seats_taken between 0 and capacity),
  constraint ck_seat_pool_waitlist check (waitlist_capacity is null or waitlist_taken <= waitlist_capacity)
);

comment on table seat_pool is
  'Claim protocol: SELECT ... FOR UPDATE on the pool row, then insert the enrollment, then increment, all in one transaction. ck_seat_pool_taken makes an over-booking a constraint violation rather than a silent oversell.';

-- ---------------------------------------------------------------------
-- Applications
-- ---------------------------------------------------------------------
create table application (
  id                uuid primary key,
  tenant_id         uuid not null references platform.tenant(id) on delete restrict,
  listing_id        uuid not null references opportunity.listing(id) on delete restrict,
  seat_pool_id      uuid references seat_pool(id) on delete restrict,
  family_profile_id uuid not null references family_profile(id) on delete restrict,
  family_member_id  uuid not null references family_member(id) on delete restrict,
  submitted_by_user_id uuid references identity.app_user(id),
  form_definition_id uuid references form_definition(id),
  status            text not null default 'draft',
  answers_snapshot  jsonb not null default '{}'::jsonb,
  eligibility_result jsonb not null default '{}'::jsonb,
  is_eligible       boolean,
  priority_score    numeric(8,3),
  started_at        timestamptz not null default now(),
  submitted_at      timestamptz,
  decided_at        timestamptz,
  decided_by        uuid references identity.app_user(id),
  decision_note     text,
  withdrawn_at      timestamptz,
  idempotency_key   text,
  created_at        timestamptz not null default now(),
  updated_at        timestamptz not null default now(),
  constraint ck_application_status check (status in
    ('draft','submitted','under_review','waitlisted','offered','accepted','declined','withdrawn','expired','rejected')),
  constraint ck_application_submitted check ((status = 'draft') = (submitted_at is null)),
  constraint ck_application_decided
    check (status not in ('accepted','declined','rejected') or decided_at is not null)
);
-- One live application per member per listing. Withdrawn/expired do not block.
create unique index ux_application_live
  on application (listing_id, family_member_id)
  where status not in ('withdrawn','expired','declined','rejected');
create unique index ux_application_idempotency
  on application (tenant_id, idempotency_key) where idempotency_key is not null;
create index ix_application_queue on application (listing_id, status, submitted_at);
create index ix_application_member on application (family_member_id, submitted_at desc);
create trigger application_touch before update on application
  for each row execute function platform.touch_updated_at();

-- Normalised answers for reporting. value_* columns are mutually exclusive.
create table application_answer (
  application_id uuid not null references application(id) on delete cascade,
  question_key   text not null,
  value_text     text,
  value_number   numeric,
  value_date     date,
  value_bool     boolean,
  value_choices  text[],
  is_sensitive   boolean not null default false,
  constraint pk_application_answer primary key (application_id, question_key),
  constraint ck_application_answer_one_value check (
    (case when value_text    is not null then 1 else 0 end
   + case when value_number  is not null then 1 else 0 end
   + case when value_date    is not null then 1 else 0 end
   + case when value_bool    is not null then 1 else 0 end
   + case when value_choices is not null then 1 else 0 end) <= 1)
);
create index ix_application_answer_key on application_answer (question_key)
  where not is_sensitive;

comment on column application_answer.is_sensitive is
  'Marks answers excluded from every report, export and aggregate: income, immigration status, disability detail, race/ethnicity when collected for a funder.';

-- ---------------------------------------------------------------------
-- Enrollment: the accepted state, and the record attendance hangs off.
-- ---------------------------------------------------------------------
create table enrollment (
  id               uuid primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete restrict,
  listing_id       uuid not null references opportunity.listing(id) on delete restrict,
  seat_pool_id     uuid references seat_pool(id) on delete restrict,
  application_id   uuid references application(id) on delete set null,
  family_member_id uuid not null references family_member(id) on delete restrict,
  youth_user_id    uuid references identity.app_user(id) on delete set null,
  org_id           uuid not null references directory.organisation(id) on delete restrict,
  seat_kind        text not null default 'enrolled',
  waitlist_position int,
  status           text not null default 'active',
  starts_on        date,
  ends_on          date,
  enrolled_at      timestamptz not null default now(),
  ended_at         timestamptz,
  end_reason       text,
  constraint ck_enrollment_seat_kind check (seat_kind in ('enrolled','waitlist')),
  constraint ck_enrollment_status check (status in
    ('active','completed','withdrawn','no_show','removed','expired')),
  constraint ck_enrollment_waitlist_position
    check ((seat_kind = 'waitlist') = (waitlist_position is not null)),
  constraint ck_enrollment_dates check (ends_on is null or starts_on is null or ends_on >= starts_on)
);
create unique index ux_enrollment_active
  on enrollment (listing_id, family_member_id)
  where status = 'active';
create unique index ux_enrollment_waitlist_position
  on enrollment (seat_pool_id, waitlist_position)
  where seat_kind = 'waitlist' and status = 'active';
create index ix_enrollment_org_active on enrollment (org_id, listing_id) where status = 'active';
create index ix_enrollment_youth on enrollment (youth_user_id) where youth_user_id is not null;

-- ---------------------------------------------------------------------
-- Waivers and e-signature
-- ---------------------------------------------------------------------
create table waiver (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  org_id      uuid references directory.organisation(id) on delete cascade,
  title       text not null,
  body_md     text not null,
  body_hash   bytea not null,
  version     int not null default 1,
  requires_guardian boolean not null default true,
  status      text not null default 'draft',
  created_at  timestamptz not null default now(),
  constraint ux_waiver_version unique (tenant_id, org_id, title, version),
  constraint ck_waiver_status check (status in ('draft','published','retired'))
);

create table listing_waiver (
  listing_id uuid not null references opportunity.listing(id) on delete cascade,
  waiver_id  uuid not null references waiver(id) on delete restrict,
  is_required boolean not null default true,
  constraint pk_listing_waiver primary key (listing_id, waiver_id)
);

-- Append-only evidence (99-rls-and-grants.sql), so its references restrict rather than set
-- null: a set-null would rewrite a signature, and the append-only trigger refuses it even
-- when no row matches, which made every application and enrolment undeletable (D46). A
-- signed waiver keeps pointing at what it was signed for; an unsigned draft can go.
create table waiver_signature (
  id               uuid primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete restrict,
  waiver_id        uuid not null references waiver(id) on delete restrict,
  enrollment_id    uuid references enrollment(id) on delete restrict,
  application_id   uuid references application(id) on delete restrict,
  family_member_id uuid not null references family_member(id) on delete restrict,
  signed_by_user_id uuid not null references identity.app_user(id) on delete restrict,
  signer_role      text not null,
  typed_name       text not null,
  signature_media_id uuid references platform.media_object(id),
  body_hash_signed bytea not null,
  signed_at        timestamptz not null default now(),
  ip_hash          bytea,
  user_agent_hash  bytea,
  constraint ck_waiver_signature_role check (signer_role in ('guardian','youth_18_plus','staff_witness')),
  constraint ck_waiver_signature_name check (length(btrim(typed_name)) > 1)
);
create index ix_waiver_signature_member on waiver_signature (family_member_id);
create unique index ux_waiver_signature_once
  on waiver_signature (waiver_id, family_member_id, body_hash_signed);
create trigger waiver_signature_append_only
  before update or delete on waiver_signature
  for each statement execute function platform.deny_write();

-- ---------------------------------------------------------------------
-- Fees. Provider-agnostic: amount, status, provider reference. Nothing
-- that would bring the application into PCI DSS scope.
-- ---------------------------------------------------------------------
create table fee_schedule (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  listing_id  uuid not null references opportunity.listing(id) on delete cascade,
  label       text not null,
  amount_cents int not null,
  currency    char(3) not null default 'USD',
  cadence     text not null default 'one_time',
  is_default  boolean not null default false,
  constraint ck_fee_amount check (amount_cents >= 0),
  constraint ck_fee_cadence check (cadence in ('one_time','weekly','monthly','per_session','seasonal'))
);
create unique index ux_fee_schedule_default on fee_schedule (listing_id) where is_default;

create table sliding_scale_tier (
  id              uuid primary key,
  fee_schedule_id uuid not null references fee_schedule(id) on delete cascade,
  label           text not null,
  household_size_min smallint,
  household_size_max smallint,
  income_band     text,
  amount_cents    int not null,
  sort_order      smallint not null default 0,
  constraint ck_sliding_amount check (amount_cents >= 0)
);

create table payment_intent (
  id              uuid primary key,
  tenant_id       uuid not null references platform.tenant(id) on delete restrict,
  enrollment_id   uuid references enrollment(id) on delete set null,
  application_id  uuid references application(id) on delete set null,
  fee_schedule_id uuid references fee_schedule(id),
  amount_cents    int not null,
  currency        char(3) not null default 'USD',
  provider        text not null,
  provider_ref    text,
  status          text not null default 'created',
  waived_reason   text,
  created_at      timestamptz not null default now(),
  updated_at      timestamptz not null default now(),
  constraint ck_payment_amount check (amount_cents >= 0),
  constraint ck_payment_status check (status in
    ('created','requires_action','processing','succeeded','failed','cancelled','refunded','waived')),
  constraint ck_payment_waived check (status <> 'waived' or waived_reason is not null),
  constraint ux_payment_provider_ref unique (provider, provider_ref)
);
create index ix_payment_intent_enrollment on payment_intent (enrollment_id);

-- ---------------------------------------------------------------------
-- db/schema/55-attendance.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 55 :: attendance
-- Roster check-in, QR and kiosk, offline capture with idempotent sync.
--
-- Attendance is the highest-risk dataset in the platform: it says where
-- a named child was at a given hour. Short retention, encrypted at rest
-- at the column level for the free-text note, every read audited.
-- =====================================================================
set search_path = attendance, public;

create table attendance_record (
  id                uuid primary key,
  tenant_id         uuid not null references platform.tenant(id) on delete restrict,
  org_id            uuid not null references directory.organisation(id) on delete restrict,
  listing_id        uuid not null references opportunity.listing(id) on delete restrict,
  enrollment_id     uuid not null references enrollment.enrollment(id) on delete cascade,
  occurrence_starts_at timestamptz not null,
  state             text not null,
  minutes_attended  smallint,
  checked_in_at     timestamptz,
  checked_out_at    timestamptz,
  method            text not null default 'manual',
  recorded_by       uuid references identity.app_user(id),
  recorded_at       timestamptz not null default now(),
  device_id         text,
  client_record_id  uuid,
  synced_at         timestamptz,
  note_enc          bytea,
  superseded_by     uuid references attendance_record(id),
  constraint ck_attendance_state check (state in ('present','absent','late','excused','left_early','unknown')),
  constraint ck_attendance_method check (method in ('manual','qr','kiosk','self_check_in','import','offline_sync')),
  constraint ck_attendance_minutes check (minutes_attended is null or minutes_attended between 0 and 1440),
  constraint ck_attendance_times check (checked_out_at is null or checked_in_at is null
                                        or checked_out_at >= checked_in_at)
);
-- One live record per enrollment per occurrence; corrections supersede.
create unique index ux_attendance_live
  on attendance_record (enrollment_id, occurrence_starts_at)
  where superseded_by is null;
-- Offline dedupe: a phone replaying its queue cannot double-write.
create unique index ux_attendance_client_record
  on attendance_record (device_id, client_record_id)
  where client_record_id is not null;
create index ix_attendance_roster
  on attendance_record (listing_id, occurrence_starts_at)
  where superseded_by is null;
create index ix_attendance_org_day
  on attendance_record (org_id, occurrence_starts_at desc);

comment on column attendance_record.note_enc is
  'Application-encrypted. Staff notes routinely contain health and behaviour detail; it is never exported or aggregated.';

create table attendance_sync_batch (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  device_id     text not null,
  submitted_by  uuid references identity.app_user(id),
  received_at   timestamptz not null default now(),
  captured_from timestamptz,
  captured_to   timestamptz,
  item_count    int not null default 0,
  applied_count int not null default 0,
  conflict_count int not null default 0,
  app_version   text,
  constraint ck_sync_counts check (applied_count + conflict_count <= item_count)
);
create index ix_sync_batch_device on attendance_sync_batch (device_id, received_at desc);

-- Rotating, short-lived, single-use check-in tokens. A QR code never
-- contains a youth identifier.
create table checkin_token (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  enrollment_id uuid references enrollment.enrollment(id) on delete cascade,
  listing_id    uuid references opportunity.listing(id) on delete cascade,
  token_hash    bytea not null,
  token_kind    text not null,
  issued_at     timestamptz not null default now(),
  expires_at    timestamptz not null,
  consumed_at   timestamptz,
  consumed_by   uuid references identity.app_user(id),
  constraint ux_checkin_token_hash unique (token_hash),
  constraint ck_checkin_token_kind check (token_kind in ('youth_badge','session_kiosk','staff_scanner')),
  constraint ck_checkin_token_window check (expires_at > issued_at),
  constraint ck_checkin_token_target check (
    (token_kind = 'youth_badge') = (enrollment_id is not null))
);
create index ix_checkin_token_sweep on checkin_token (expires_at) where consumed_at is null;

create table kiosk_device (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  org_id        uuid not null references directory.organisation(id) on delete cascade,
  site_id       uuid references directory.site(id) on delete set null,
  device_id     text not null,
  label         text not null,
  enrolled_by   uuid references identity.app_user(id),
  enrolled_at   timestamptz not null default now(),
  last_seen_at  timestamptz,
  app_version   text,
  revoked_at    timestamptz,
  revoked_reason text,
  wipe_requested_at timestamptz,
  constraint ux_kiosk_device unique (tenant_id, device_id)
);
create index ix_kiosk_device_org on kiosk_device (org_id) where revoked_at is null;

comment on column kiosk_device.wipe_requested_at is
  'Set when a staff member leaves or a device is lost. The mobile client purges its encrypted offline roster on next contact, and refuses to open without contact after 72h.';

-- ---------------------------------------------------------------------
-- db/schema/60-learning.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 60 :: learning
-- Learner portfolio, participation history, skills, projects,
-- Open Badges 3.0 issuance and verification, playlists and unlocks.
-- =====================================================================
set search_path = learning, public;

create table learner_profile (
  user_id        uuid primary key references identity.app_user(id) on delete cascade,
  tenant_id      uuid not null references platform.tenant(id) on delete cascade,
  display_name   text not null,
  headline       text,
  bio            text,
  avatar_media_id uuid references platform.media_object(id),
  visibility     text not null default 'private',
  public_slug    citext,
  total_hours    numeric(8,2) not null default 0,
  created_at     timestamptz not null default now(),
  updated_at     timestamptz not null default now(),
  constraint ck_learner_visibility check (visibility in ('private','mentors','org','link_only','public')),
  constraint ux_learner_public_slug unique (tenant_id, public_slug),
  -- A public portfolio needs a slug and must not carry a legal name; the
  -- application enforces display_name <> legal name, the schema enforces
  -- that nothing public exists without an explicit slug.
  constraint ck_learner_public_slug
    check (visibility not in ('link_only','public') or public_slug is not null)
);
create trigger learner_profile_touch before update on learner_profile
  for each row execute function platform.touch_updated_at();

create table learner_goal (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  title       text not null,
  detail      text,
  target_term_id uuid references platform.taxonomy_term(id),
  target_date date,
  status      text not null default 'active',
  created_at  timestamptz not null default now(),
  achieved_at timestamptz,
  constraint ck_learner_goal_status check (status in ('active','achieved','paused','abandoned'))
);
create index ix_learner_goal_user on learner_goal (user_id) where status = 'active';

-- Participation is the spine of the portfolio: one row per youth per
-- program engagement, with hours either derived from attendance or
-- self-reported and provider-verified.
create table participation_record (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete restrict,
  user_id       uuid not null references identity.app_user(id) on delete cascade,
  listing_id    uuid references opportunity.listing(id) on delete set null,
  enrollment_id uuid references enrollment.enrollment(id) on delete set null,
  org_id        uuid references directory.organisation(id) on delete set null,
  title_snapshot text not null,
  org_name_snapshot text,
  started_on    date not null,
  ended_on      date,
  sessions_attended int not null default 0,
  hours         numeric(7,2) not null default 0,
  source        text not null,
  verified_by   uuid references identity.app_user(id),
  verified_at   timestamptz,
  is_hidden     boolean not null default false,
  created_at    timestamptz not null default now(),
  constraint ck_participation_source check (source in
    ('attendance','provider_entry','self_reported','import','district_feed')),
  constraint ck_participation_hours check (hours >= 0 and hours <= 10000),
  constraint ck_participation_dates check (ended_on is null or ended_on >= started_on)
);
create index ix_participation_user on participation_record (user_id, started_on desc)
  where not is_hidden;
create unique index ux_participation_enrollment
  on participation_record (enrollment_id) where enrollment_id is not null;

comment on column participation_record.title_snapshot is
  'Denormalised on purpose: the portfolio belongs to the young person and must survive the listing or the organisation being deleted.';

create table learner_skill (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  term_id     uuid not null references platform.taxonomy_term(id) on delete restrict,
  level       smallint,
  evidence_kind text,
  evidence_ref_id uuid,
  asserted_by uuid references identity.app_user(id),
  asserted_at timestamptz not null default now(),
  constraint ck_learner_skill_level check (level is null or level between 1 and 4),
  constraint ck_learner_skill_evidence check (evidence_kind is null or evidence_kind in
    ('badge','project','participation','assessment','mentor_endorsement','self_assessment'))
);
create unique index ux_learner_skill
  on learner_skill (user_id, term_id,
                    coalesce(evidence_ref_id, '00000000-0000-0000-0000-000000000000'::uuid));
create index ix_learner_skill_user on learner_skill (user_id);

create table project (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  user_id       uuid not null references identity.app_user(id) on delete cascade,
  title         text not null,
  description   text,
  listing_id    uuid references opportunity.listing(id) on delete set null,
  visibility    text not null default 'private',
  status        text not null default 'draft',
  approved_by   uuid references identity.app_user(id),
  approved_at   timestamptz,
  -- What staff asked to change when they sent it back (D69); cleared when it is approved.
  review_note   text,
  guardian_consent_id uuid references identity.parental_consent(id),
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  constraint ck_project_visibility check (visibility in ('private','mentors','org','link_only','public')),
  constraint ck_project_status check (status in ('draft','submitted','approved','published','removed')),
  -- Public publication of a minor's work requires both staff approval
  -- and, for under-13, a recorded showcase consent.
  constraint ck_project_public_needs_approval
    check (visibility not in ('link_only','public') or (approved_at is not null and status = 'published'))
);
create index ix_project_user on project (user_id, created_at desc);
create index ix_project_review on project (tenant_id, status) where status = 'submitted';

create table project_media (
  project_id uuid not null references project(id) on delete cascade,
  media_id   uuid not null references platform.media_object(id) on delete restrict,
  caption    text,
  alt_text   text not null,
  sort_order smallint not null default 0,
  constraint pk_project_media primary key (project_id, media_id),
  constraint ck_project_media_alt check (length(btrim(alt_text)) > 0)
);

-- ---------------------------------------------------------------------
-- Open Badges 3.0 (W3C Verifiable Credentials 2.0 data model).
-- Issuer identity is did:web served from /.well-known/did.json per
-- tenant; signing keys are Ed25519 held by reference in the key vault.
-- ---------------------------------------------------------------------
create table issuer_profile (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  org_id      uuid references directory.organisation(id) on delete cascade,
  did         text not null,
  name        text not null,
  url         text,
  image_media_id uuid references platform.media_object(id),
  email       citext,
  status      text not null default 'active',
  created_at  timestamptz not null default now(),
  constraint ux_issuer_did unique (did),
  constraint ck_issuer_did check (did ~ '^did:(web|key):'),
  constraint ck_issuer_status check (status in ('active','suspended','retired'))
);

create table issuer_key (
  id            uuid primary key,
  issuer_id     uuid not null references issuer_profile(id) on delete cascade,
  key_id        text not null,
  algorithm     text not null default 'Ed25519',
  public_jwk    jsonb not null,
  private_key_ref text not null,
  status        text not null default 'active',
  activated_at  timestamptz not null default now(),
  retired_at    timestamptz,
  constraint ux_issuer_key unique (issuer_id, key_id),
  -- RS256: what Open Badges 3.0's JWT proofs require issuers to support (D66).
  constraint ck_issuer_key_alg check (algorithm in ('Ed25519','ES256','RS256')),
  constraint ck_issuer_key_status check (status in ('active','retired','compromised'))
);
create unique index ux_issuer_key_active on issuer_key (issuer_id) where status = 'active';

comment on column issuer_key.private_key_ref is
  'KMS/vault URI. Private key material must never exist in this database, in a backup of it, or in a migration.';

create table badge_class (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  issuer_id     uuid not null references issuer_profile(id) on delete restrict,
  slug          citext not null,
  name          text not null,
  description   text not null,
  criteria_md   text not null,
  criteria_url  text,
  -- Its own picture (D87), chosen while it's a draft: a public media object with its smaller
  -- copies (D112), shown once the badge is published; none, the generated one.
  image_media_id uuid references platform.media_object(id),
  version       int not null default 1,
  level         text,
  tags          text[] not null default '{}',
  alignment     jsonb not null default '[]'::jsonb,
  expires_after_months smallint,
  status        text not null default 'draft',
  created_at    timestamptz not null default now(),
  constraint ux_badge_class_slug unique (tenant_id, slug, version),
  constraint ck_badge_class_status check (status in ('draft','published','retired')),
  constraint ck_badge_class_criteria check (length(btrim(criteria_md)) > 20),
  constraint ck_badge_alignment check (jsonb_typeof(alignment) = 'array')
);

create table badge_assertion (
  id                uuid primary key,
  tenant_id         uuid not null references platform.tenant(id) on delete restrict,
  badge_class_id    uuid not null references badge_class(id) on delete restrict,
  recipient_user_id uuid not null references identity.app_user(id) on delete cascade,
  -- OB hashed recipient identity: sha256(identifier || salt), as both OB versions specify
  recipient_identity_hash bytea not null,
  recipient_salt    bytea not null,
  issued_on         timestamptz not null default now(),
  expires_on        timestamptz,
  narrative         text,
  evidence          jsonb not null default '[]'::jsonb,
  issuer_key_id     uuid references issuer_key(id),
  credential_jwt    text,
  credential_json   jsonb,
  verify_slug       citext not null,
  revoked_at        timestamptz,
  revocation_reason text,
  awarded_by        uuid references identity.app_user(id),
  -- The enrolment it was awarded for (D66): names the recipient to the organisation only as
  -- the family's share does, and only while it does.
  enrollment_id     uuid references enrollment.enrollment(id) on delete set null,
  source_playlist_enrollment_id uuid,
  -- The county's training completion it was awarded for (D135): workforce.course_enrollment,
  -- which this schema comes before, so no key. The recipient is an adult.
  source_course_enrollment_id uuid,
  constraint ux_badge_assertion_verify_slug unique (verify_slug),
  constraint ux_badge_assertion_once unique (badge_class_id, recipient_user_id, issued_on),
  constraint ck_badge_assertion_expiry check (expires_on is null or expires_on > issued_on),
  constraint ck_badge_assertion_revoked
    check ((revoked_at is null) = (revocation_reason is null)),
  constraint ck_badge_assertion_proof
    check (credential_jwt is not null or credential_json is not null)
);
create index ix_badge_assertion_recipient on badge_assertion (recipient_user_id, issued_on desc)
  where revoked_at is null;
create index ix_badge_assertion_class on badge_assertion (badge_class_id);

comment on table badge_assertion is
  'The public verification endpoint resolves verify_slug and returns the signed credential plus revocation status. It never reveals the recipient''s name or any identifier beyond what the credential itself contains.';

-- ---------------------------------------------------------------------
-- Playlists
-- ---------------------------------------------------------------------
create table playlist (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  org_id        uuid references directory.organisation(id) on delete set null,
  slug          citext not null,
  title         text not null,
  description   text,
  hero_media_id uuid references platform.media_object(id),
  is_ordered    boolean not null default true,
  age_min       smallint,
  age_max       smallint,
  estimated_hours numeric(6,2),
  completion_badge_class_id uuid references badge_class(id) on delete set null,
  required_step_count smallint,
  status        text not null default 'draft',
  created_by    uuid references identity.app_user(id),
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  constraint ux_playlist_slug unique (tenant_id, slug),
  constraint ck_playlist_status check (status in ('draft','published','archived')),
  constraint ck_playlist_ages check (age_min is null or age_max is null or age_min <= age_max)
);

create table playlist_step (
  id          uuid primary key,
  playlist_id uuid not null references playlist(id) on delete cascade,
  sort_order  smallint not null,
  step_kind   text not null,
  title       text not null,
  instructions_md text,
  listing_id  uuid references opportunity.listing(id) on delete set null,
  external_url text,
  expected_minutes smallint,
  is_required boolean not null default true,
  requires_review boolean not null default false,
  -- A quiz (D92): its questions, each with its options and the right one, and the share to get right.
  quiz        jsonb,
  quiz_pass_percent smallint,
  constraint ux_playlist_step_order unique (playlist_id, sort_order),
  constraint ck_playlist_step_kind check (step_kind in
    ('attend_listing','external_activity','upload_artifact','reflection','quiz','mentor_checkin')),
  constraint ck_playlist_step_target check (
    case step_kind
      when 'attend_listing'     then listing_id is not null
      when 'external_activity'  then external_url is not null
      when 'quiz'               then quiz is not null and jsonb_typeof(quiz) = 'array' and quiz_pass_percent is not null
      else true
    end),
  constraint ck_playlist_step_pass check (quiz_pass_percent is null or quiz_pass_percent between 1 and 100)
);

create table playlist_enrollment (
  id           uuid primary key,
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  playlist_id  uuid not null references playlist(id) on delete cascade,
  user_id      uuid not null references identity.app_user(id) on delete cascade,
  started_at   timestamptz not null default now(),
  completed_at timestamptz,
  awarded_assertion_id uuid references badge_assertion(id) on delete set null,
  constraint ux_playlist_enrollment unique (playlist_id, user_id)
);
create index ix_playlist_enrollment_user on playlist_enrollment (user_id);

create table playlist_step_progress (
  playlist_enrollment_id uuid not null references playlist_enrollment(id) on delete cascade,
  step_id      uuid not null references playlist_step(id) on delete cascade,
  state        text not null default 'not_started',
  evidence_project_id uuid references project(id) on delete set null,
  reflection   text,
  completed_at timestamptz,
  reviewed_by  uuid references identity.app_user(id),
  reviewed_at  timestamptz,
  review_note  text,
  -- A quiz's last try (D92): how many they got right, and how many tries. Never their answers.
  quiz_correct smallint,
  quiz_attempts smallint not null default 0,
  constraint pk_playlist_step_progress primary key (playlist_enrollment_id, step_id),
  constraint ck_step_progress_state check (state in
    ('not_started','in_progress','submitted','completed','needs_rework','skipped')),
  constraint ck_step_progress_completed check ((state = 'completed') = (completed_at is not null))
);

-- Badges that unlock opportunities or playlists.
create table unlock_rule (
  id              uuid primary key,
  tenant_id       uuid not null references platform.tenant(id) on delete cascade,
  badge_class_id  uuid not null references badge_class(id) on delete cascade,
  unlocks_kind    text not null,
  unlocks_listing_id uuid references opportunity.listing(id) on delete cascade,
  unlocks_playlist_id uuid references playlist(id) on delete cascade,
  constraint ck_unlock_kind check (unlocks_kind in ('listing','playlist')),
  constraint ck_unlock_target check (
    (unlocks_listing_id is not null)::int + (unlocks_playlist_id is not null)::int = 1)
);
create index ix_unlock_rule_badge on unlock_rule (badge_class_id);

create table portfolio_export (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  format      text not null,
  media_id    uuid references platform.media_object(id),
  requested_at timestamptz not null default now(),
  completed_at timestamptz,
  expires_at  timestamptz,
  constraint ck_portfolio_export_format check (format in ('pdf','json_ob3','zip','clr2'))
);

-- ---------------------------------------------------------------------
-- db/schema/70-community.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 70 :: community
-- Private cohort spaces, posts, challenges, submissions, mentor
-- feedback with rubrics, showcase, moderation.
--
-- THE SAFETY RULES IN THIS SCHEMA ARE NOT CONFIGURABLE.
--   * There is no table that can hold a 1:1 adult-to-minor conversation.
--     conversation has no "pair" shape; enforce_safe_conversation() rejects
--     any participant set that is one adult and one minor.
--   * Every adult-to-youth message lands in a conversation whose
--     org_id is set, and org admins are implicit readers (org_visible).
--   * Every post and submission starts life unpublished and passes
--     automated screening before it is visible to anyone but its author.
-- =====================================================================
set search_path = community, public;

create table space (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  org_id        uuid not null references directory.organisation(id) on delete cascade,
  listing_id    uuid references opportunity.listing(id) on delete set null,
  space_kind    text not null,
  name          text not null,
  description   text,
  visibility    text not null default 'members',
  status        text not null default 'active',
  min_age       smallint,
  created_by    uuid references identity.app_user(id),
  created_at    timestamptz not null default now(),
  archived_at   timestamptz,
  constraint ck_space_kind check (space_kind in ('cohort','program','challenge','interest_club','staff_room')),
  constraint ck_space_visibility check (visibility in ('members','org','tenant')),
  constraint ck_space_status check (status in ('active','archived','suspended'))
);
create index ix_space_org on space (org_id) where status = 'active';
-- One open space per activity (D120): archive it to open another.
create unique index ux_space_listing_active on space (listing_id) where listing_id is not null and status = 'active';

create table space_member (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  space_id    uuid not null references space(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  member_role text not null,
  is_minor    boolean not null,
  joined_at   timestamptz not null default now(),
  left_at     timestamptz,
  muted_until timestamptz,
  constraint ck_space_member_role check (member_role in ('youth','mentor','staff','admin','observer')),
  -- A minor can only ever hold the youth role.
  constraint ck_space_member_minor_role check (not is_minor or member_role = 'youth')
);
create unique index ux_space_member_active on space_member (space_id, user_id)
  where left_at is null;
create index ix_space_member_user on space_member (user_id) where left_at is null;
-- A space containing minors must have at least two adults; enforced by the
-- module on add/remove, with this index to make the check a single lookup.
create index ix_space_member_adults on space_member (space_id)
  where left_at is null and not is_minor;

-- is_minor is the account's, never the caller's to say; and a child's account (under 13) is
-- never an active member: plan/04 gives C12 no spaces.post or spaces.view (D120).
create or replace function community.set_space_member_minor() returns trigger
  language plpgsql as $fn$
declare
  v_kind text;
begin
  select account_kind into v_kind from identity.app_user where id = new.user_id;
  if v_kind is null then
    raise exception 'space member % is not a known account', new.user_id
      using errcode = '23503';
  end if;
  if v_kind = 'child' and new.left_at is null then
    raise exception 'a child''s account cannot be a member of a space'
      using errcode = '23514';
  end if;
  new.is_minor := v_kind in ('youth', 'child');
  return new;
end
$fn$;
create trigger space_member_minor
  before insert or update of user_id, is_minor, left_at on space_member
  for each row execute function community.set_space_member_minor();

-- A space with a minor in it has at least two adults who aren't there as young people: staff,
-- mentors or admins (D120). Checked at commit, as enforce_safe_conversation() is, so a change
-- that adds a second adult and a young person together passes; the module checks first.
create or replace function community.enforce_safe_space() returns trigger
  language plpgsql as $fn$
declare
  v_space_id uuid := coalesce(new.space_id, old.space_id);
  v_minors int;
  v_adults int;
begin
  select count(*) filter (where is_minor),
         count(*) filter (where not is_minor and member_role <> 'youth')
    into v_minors, v_adults
  from community.space_member
  where space_id = v_space_id
    and left_at is null;

  if v_minors > 0 and v_adults < 2 then
    raise exception
      'a space with a minor in it requires at least two adult members who are not youth (found %)', v_adults
      using errcode = '23514',
            hint = 'add a second member of staff before the young people';
  end if;
  return null;
end
$fn$;
create constraint trigger space_member_safety
  after insert or update or delete on space_member
  deferrable initially deferred
  for each row execute function community.enforce_safe_space();

create table post (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  space_id      uuid not null references space(id) on delete cascade,
  author_user_id uuid not null references identity.app_user(id) on delete cascade,
  author_is_minor boolean not null,
  body          text,
  state         text not null default 'screening',
  screen_result jsonb,
  screened_at   timestamptz,
  published_at  timestamptz,
  held_reason   text,
  removed_at    timestamptz,
  removed_by    uuid references identity.app_user(id),
  reply_to_id   uuid references post(id) on delete cascade,
  reply_count   int not null default 0,
  created_at    timestamptz not null default now(),
  edited_at     timestamptz,
  constraint ck_post_state check (state in ('screening','published','held','removed','deleted_by_author')),
  constraint ck_post_published check ((state = 'published') = (published_at is not null)),
  constraint ck_post_held check (state <> 'held' or held_reason is not null),
  constraint ck_post_body check (body is null or length(body) <= 8000)
);
create index ix_post_space_feed on post (space_id, published_at desc) where state = 'published';
create index ix_post_moderation on post (tenant_id, created_at) where state in ('screening','held');
create index ix_post_author on post (author_user_id);

create table post_media (
  post_id  uuid not null references post(id) on delete cascade,
  media_id uuid not null references platform.media_object(id) on delete restrict,
  alt_text text not null,
  constraint pk_post_media primary key (post_id, media_id),
  constraint ck_post_media_alt check (length(btrim(alt_text)) > 0)
);

create table challenge (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  space_id    uuid not null references space(id) on delete cascade,
  title       text not null,
  brief_md    text not null,
  rubric_id   uuid,
  opens_at    timestamptz,
  due_at      timestamptz,
  badge_class_id uuid references learning.badge_class(id) on delete set null,
  status      text not null default 'draft',
  created_by  uuid references identity.app_user(id),
  created_at  timestamptz not null default now(),
  closed_at   timestamptz,
  constraint ck_challenge_status check (status in ('draft','open','closed','archived')),
  constraint ck_challenge_window check (due_at is null or opens_at is null or due_at > opens_at),
  constraint ck_challenge_closed check ((status in ('closed','archived')) = (closed_at is not null))
);
create index ix_challenge_space on challenge (space_id, created_at desc);

-- An organisation's rubric (D125): criteria scored 0 to scale_max, each with a weight. Written by
-- its admins, chosen for a challenge as it's set, and fixed once a score uses it; archived, it's
-- no longer offered, and challenges that have it keep it.
create table rubric (
  id         uuid primary key,
  tenant_id  uuid not null references platform.tenant(id) on delete cascade,
  org_id     uuid references directory.organisation(id) on delete cascade,
  name       text not null,
  scale_max  smallint not null default 4,
  created_by uuid references identity.app_user(id) on delete set null,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now(),
  archived_at timestamptz,
  constraint ck_rubric_scale check (scale_max between 2 and 10),
  constraint ck_rubric_name check (length(btrim(name)) between 1 and 120)
);
create index ix_rubric_org on rubric (org_id, name);
alter table challenge
  add constraint fk_challenge_rubric foreign key (rubric_id) references rubric(id) on delete set null;

create table rubric_criterion (
  id         uuid primary key,
  rubric_id  uuid not null references rubric(id) on delete cascade,
  code       text not null,
  label      text not null,
  descriptor_md text,
  weight     numeric(5,2) not null default 1,
  sort_order smallint not null default 0,
  constraint ux_rubric_criterion unique (rubric_id, code),
  constraint ck_rubric_weight check (weight > 0 and weight <= 10),
  constraint ck_rubric_criterion_text check (length(btrim(label)) between 1 and 120
    and (descriptor_md is null or length(descriptor_md) <= 500))
);

create table submission (
  id           uuid primary key,
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  challenge_id uuid not null references challenge(id) on delete cascade,
  author_user_id uuid not null references identity.app_user(id) on delete cascade,
  project_id   uuid references learning.project(id) on delete set null,
  body         text,
  state        text not null default 'draft',
  submitted_at timestamptz,
  screen_result jsonb,
  screened_at  timestamptz,
  created_at   timestamptz not null default now(),
  -- When its author last saved it (D122): a draft, or work sent back for another go.
  updated_at   timestamptz not null default now(),
  constraint ux_submission_once unique (challenge_id, author_user_id),
  constraint ck_submission_state check (state in
    ('draft','screening','submitted','feedback_given','accepted','needs_rework','removed'))
);
create index ix_submission_challenge on submission (challenge_id, state);

create table feedback (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  submission_id uuid not null references submission(id) on delete cascade,
  mentor_user_id uuid not null references identity.app_user(id) on delete restrict,
  comment       text,
  is_org_visible boolean not null default true,
  -- What the feedback decided (D122): the work accepted, or sent back for another go; null for a comment alone.
  outcome       text,
  created_at    timestamptz not null default now(),
  -- Mentor feedback on a minor's work is always visible to org admins.
  constraint ck_feedback_org_visible check (is_org_visible),
  constraint ck_feedback_outcome check (outcome is null or outcome in ('accepted','needs_rework'))
);
create index ix_feedback_submission on feedback (submission_id);

create table feedback_score (
  feedback_id  uuid not null references feedback(id) on delete cascade,
  criterion_id uuid not null references rubric_criterion(id) on delete restrict,
  score        smallint not null,
  note         text,
  constraint pk_feedback_score primary key (feedback_id, criterion_id),
  constraint ck_feedback_score check (score between 0 and 10)
);
create index ix_feedback_score_criterion on feedback_score (criterion_id);

-- ---------------------------------------------------------------------
-- Messaging. Group- or org-scoped only.
-- ---------------------------------------------------------------------
create table conversation (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  org_id      uuid not null references directory.organisation(id) on delete cascade,
  space_id    uuid references space(id) on delete cascade,
  listing_id  uuid references opportunity.listing(id) on delete set null,
  conversation_kind text not null,
  subject     text,
  is_org_visible boolean not null default true,
  includes_minor boolean not null default false,
  adult_participant_count smallint not null default 0,
  created_by  uuid references identity.app_user(id),
  created_at  timestamptz not null default now(),
  closed_at   timestamptz,
  constraint ck_conversation_kind check (conversation_kind in
    ('space_group','org_to_family','org_broadcast','staff_internal','mentor_to_org')),
  -- Any conversation that includes a minor must be org-visible and carry
  -- at least two adults. There is no configuration that relaxes this.
  constraint ck_conversation_minor_safety
    check (not includes_minor or (is_org_visible and adult_participant_count >= 2)),
  constraint ck_conversation_broadcast check (conversation_kind <> 'org_broadcast' or space_id is null)
);
create index ix_conversation_org on conversation (org_id, created_at desc);
create index ix_conversation_space on conversation (space_id) where space_id is not null;

create table conversation_participant (
  conversation_id uuid not null references conversation(id) on delete cascade,
  user_id         uuid not null references identity.app_user(id) on delete cascade,
  participant_role text not null,
  is_minor        boolean not null,
  is_implicit_reader boolean not null default false,
  added_at        timestamptz not null default now(),
  removed_at      timestamptz,
  last_read_at    timestamptz,
  constraint pk_conversation_participant primary key (conversation_id, user_id),
  constraint ck_participant_role check (participant_role in
    ('youth','guardian','staff','mentor','org_admin_observer')),
  constraint ck_participant_minor_role check (not is_minor or participant_role = 'youth')
);
create index ix_participant_user on conversation_participant (user_id) where removed_at is null;

-- Who is a minor is the database's answer, not the caller's (D53): a youth or
-- child account is a minor whatever is_minor says, so no write can pass a minor
-- off as an adult to make a pair look like a group. A participant whose account
-- isn't visible is refused rather than guessed at.
create or replace function community.set_participant_minor() returns trigger
  language plpgsql as $fn$
declare
  v_kind text;
begin
  select account_kind into v_kind from identity.app_user where id = new.user_id;
  if v_kind is null then
    raise exception 'conversation participant % is not a known account', new.user_id
      using errcode = '23503';
  end if;
  new.is_minor := v_kind in ('youth', 'child');
  return new;
end
$fn$;
create trigger conversation_participant_minor
  before insert or update of user_id, is_minor on conversation_participant
  for each row execute function community.set_participant_minor();

-- Maintains conversation.includes_minor / adult_participant_count and
-- rejects the adult-minor pair shape outright.
create or replace function community.enforce_safe_conversation() returns trigger
  language plpgsql as $fn$
declare
  v_conversation_id uuid := coalesce(new.conversation_id, old.conversation_id);
  v_minors  int;
  v_adults  int;
begin
  select count(*) filter (where is_minor),
         count(*) filter (where not is_minor)
    into v_minors, v_adults
  from community.conversation_participant
  where conversation_id = v_conversation_id
    and removed_at is null;

  update community.conversation
     set includes_minor = (v_minors > 0),
         adult_participant_count = v_adults,
         is_org_visible = case when v_minors > 0 then true else is_org_visible end
   where id = v_conversation_id;

  if v_minors > 0 and v_adults < 2 then
    raise exception
      'a conversation including a minor requires at least two adult participants (found % adult(s))', v_adults
      using errcode = '23514',
            hint = 'add the organisation admin as an observer, or use a space-scoped group conversation';
  end if;
  return null;
end
$fn$;
create constraint trigger conversation_participant_safety
  after insert or update or delete on conversation_participant
  deferrable initially deferred
  for each row execute function community.enforce_safe_conversation();

create table message (
  id              uuid primary key,
  tenant_id       uuid not null references platform.tenant(id) on delete cascade,
  conversation_id uuid not null references conversation(id) on delete cascade,
  sender_user_id  uuid not null references identity.app_user(id) on delete restrict,
  body            text not null,
  state           text not null default 'screening',
  screen_result   jsonb,
  sent_at         timestamptz not null default now(),
  edited_at       timestamptz,
  removed_at      timestamptz,
  removed_by      uuid references identity.app_user(id),
  constraint ck_message_state check (state in ('screening','sent','held','removed')),
  constraint ck_message_body check (length(body) between 1 and 8000)
);
create index ix_message_conversation on message (conversation_id, sent_at desc) where state = 'sent';
create index ix_message_moderation on message (tenant_id, sent_at) where state in ('screening','held');

create table message_media (
  message_id uuid not null references message(id) on delete cascade,
  media_id   uuid not null references platform.media_object(id) on delete restrict,
  constraint pk_message_media primary key (message_id, media_id)
);

-- ---------------------------------------------------------------------
-- Screening, reporting, moderation
-- ---------------------------------------------------------------------
create table screening_result (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  target_kind   text not null,
  target_id     uuid not null,
  provider      text not null,
  decision      text not null,
  labels        jsonb not null default '{}'::jsonb,
  pii_spans     jsonb not null default '[]'::jsonb,
  model_version text,
  latency_ms    int,
  created_at    timestamptz not null default now(),
  constraint ck_screening_target check (target_kind in ('post','message','submission','project','asset_photo','profile_text')),
  constraint ck_screening_decision check (decision in ('pass','redact','hold','block','error'))
);
create index ix_screening_target on screening_result (target_kind, target_id);

comment on column screening_result.pii_spans is
  'Character offsets of detected phone numbers, addresses, emails and handles in youth-authored text. The module redacts or holds; it never silently publishes.';

create table report (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  target_kind   text not null,
  target_id     uuid not null,
  target_space_id uuid references space(id) on delete set null,
  reporter_user_id uuid references identity.app_user(id) on delete set null,
  reporter_is_minor boolean not null default false,
  reason_code   text not null,
  details       text,
  severity      text not null default 'normal',
  state         text not null default 'open',
  assigned_to   uuid references identity.app_user(id),
  acknowledged_at timestamptz,
  resolved_at   timestamptz,
  resolution    text,
  escalated_at  timestamptz,
  escalation_note text,
  created_at    timestamptz not null default now(),
  constraint ck_report_target check (target_kind in
    ('post','message','submission','project','user','space','listing','asset_photo',
     'showcase_item','portfolio')),
  constraint ck_report_reason check (reason_code in
    ('harassment','sexual_content','grooming_concern','self_harm','violence','hate_speech',
     'personal_information','spam','off_topic','copyright','safety_other','inaccurate_listing')),
  constraint ck_report_severity check (severity in ('normal','high','critical')),
  constraint ck_report_state check (state in ('open','triaged','actioned','dismissed','escalated')),
  constraint ck_report_resolved check (state not in ('actioned','dismissed') or resolved_at is not null)
);
create index ix_report_queue on report (tenant_id, severity desc, created_at)
  where state in ('open','triaged');
create index ix_report_target on report (target_kind, target_id);

comment on constraint ck_report_reason on report is
  'grooming_concern and self_harm are routed to the critical queue with a 1-hour acknowledgement SLA and a mandated-reporter escalation path, independent of the reporter''s chosen severity.';

create table moderation_action (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  report_id   uuid references report(id) on delete set null,
  target_kind text not null,
  target_id   uuid not null,
  action      text not null,
  actor_user_id uuid not null references identity.app_user(id) on delete restrict,
  reason      text not null,
  duration_hours int,
  occurred_at timestamptz not null default now(),
  constraint ck_moderation_action check (action in
    ('publish','redact','hold','remove','warn','mute','suspend_user','remove_from_space',
     'suspend_org','escalate_external','no_action','restore')),
  constraint ck_moderation_reason check (length(btrim(reason)) > 0)
);
create index ix_moderation_action_target on moderation_action (target_kind, target_id, occurred_at desc);
create index ix_moderation_action_actor on moderation_action (actor_user_id, occurred_at desc);
create trigger moderation_action_append_only
  before update or delete on moderation_action
  for each statement execute function platform.deny_write();

-- A moderator's measure against a person (D119): a mute keeps an adult from writing in any
-- conversation with a young person; a suspension keeps the account from signing in or acting
-- (identity.app_user.status, which Identity keeps). Each lasts until ends_at unless lifted, and
-- names the message it came from. Its decisions are moderation_action rows too.
create table person_restriction (
  id                uuid primary key,
  tenant_id         uuid not null references platform.tenant(id) on delete cascade,
  user_id           uuid not null references identity.app_user(id) on delete cascade,
  kind              text not null,
  reason            text not null,
  imposed_by        uuid not null references identity.app_user(id) on delete restrict,
  source_message_id uuid references message(id) on delete set null,
  starts_at         timestamptz not null default now(),
  ends_at           timestamptz not null,
  lifted_at         timestamptz,
  lifted_by         uuid references identity.app_user(id) on delete restrict,
  lift_reason       text,
  constraint ck_person_restriction_kind check (kind in ('mute','suspend')),
  constraint ck_person_restriction_reason check (length(btrim(reason)) > 0),
  constraint ck_person_restriction_span check (ends_at > starts_at),
  constraint ck_person_restriction_lift check ((lifted_at is null) = (lifted_by is null) and (lifted_at is null) = (lift_reason is null))
);
create index ix_person_restriction_user on person_restriction (user_id, kind, ends_at) where lifted_at is null;
create index ix_person_restriction_message on person_restriction (source_message_id) where source_message_id is not null;

-- Work on the site's public showcase (D124). Staff of the organisation propose it (approved_by,
-- approved_at), with what it says as it was approved (title, body) and a caption; it's public only
-- once its author says yes (published_at), with the name they chose for their portfolio. Declined
-- before it was shown, or taken down after, is unpublished_at, by its author, the organisation's
-- staff or the county. One item per piece of work, ever: what's declined isn't asked again.
create table showcase_item (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  org_id        uuid not null references directory.organisation(id) on delete cascade,
  author_user_id uuid not null references identity.app_user(id) on delete cascade,
  project_id    uuid references learning.project(id) on delete cascade,
  submission_id uuid references submission(id) on delete cascade,
  title         text not null,
  body          text not null,
  org_name      text not null,
  display_name  text,
  caption       text,
  approved_by   uuid not null references identity.app_user(id) on delete restrict,
  approved_at   timestamptz not null default now(),
  guardian_consent_id uuid references identity.parental_consent(id),
  -- Whether a guardian's consent decides for this author (a child account, or a teenager a
  -- verified guardian manages), as the capability calculator decides it; a teenager without a
  -- guardian link consents for themselves.
  guardian_managed boolean not null default false,
  published_at  timestamptz,
  unpublished_at timestamptz,
  unpublished_by uuid references identity.app_user(id) on delete set null,
  unpublish_reason text,
  constraint ck_showcase_source check (
    (project_id is not null)::int + (submission_id is not null)::int = 1),
  constraint ck_showcase_text check (length(btrim(title)) between 1 and 200 and length(body) <= 10000
    and (caption is null or length(btrim(caption)) between 1 and 300)),
  -- Shown with a name, the author's own choice.
  constraint ck_showcase_named check (published_at is null or display_name is not null),
  -- A guardian-managed author's work may not be published without a recorded showcase consent.
  constraint ck_showcase_minor_consent
    check (published_at is null or not guardian_managed or guardian_consent_id is not null),
  constraint ck_showcase_unpublished check (unpublished_at is null or unpublished_at >= approved_at),
  constraint ck_showcase_reason check (unpublish_reason is null or length(unpublish_reason) <= 500)
);
create unique index ux_showcase_project on showcase_item (project_id) where project_id is not null;
create unique index ux_showcase_submission on showcase_item (submission_id) where submission_id is not null;
create index ix_showcase_published on showcase_item (tenant_id, published_at desc)
  where published_at is not null and unpublished_at is null;
create index ix_showcase_org on showcase_item (org_id, approved_at desc);
create index ix_showcase_author on showcase_item (author_user_id);

-- ---------------------------------------------------------------------
-- db/schema/80-workforce.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 80 :: workforce
-- Mentor profiles and availability, training catalogue and credentials,
-- vetted curriculum library, gig board with matching and hours logging.
-- Clearance status lives in directory.staff_clearance (status + expiry only).
-- =====================================================================
set search_path = workforce, public;

create table mentor_profile (
  user_id        uuid primary key references identity.app_user(id) on delete cascade,
  tenant_id      uuid not null references platform.tenant(id) on delete cascade,
  -- The name organisations' staff find them by (D129).
  display_name   text,
  headline       text,
  bio            text,
  avatar_media_id uuid references platform.media_object(id),
  languages      text[] not null default '{}',
  skill_term_ids uuid[] not null default '{}',
  home_neighbourhood_id uuid references platform.neighbourhood(id),
  max_travel_m   int,
  willing_virtual boolean not null default true,
  weekly_hours_sought smallint,
  status         text not null default 'draft',
  is_searchable  boolean not null default false,
  created_at     timestamptz not null default now(),
  updated_at     timestamptz not null default now(),
  constraint ck_mentor_status check (status in ('draft','pending_review','active','paused','suspended','retired')),
  constraint ck_mentor_travel check (max_travel_m is null or max_travel_m between 500 and 160000),
  constraint ck_mentor_hours check (weekly_hours_sought is null or weekly_hours_sought between 1 and 60),
  -- A mentor is only discoverable once active. Clearance currency is
  -- checked by the module against directory.staff_clearance before a match.
  constraint ck_mentor_searchable check (not is_searchable or status = 'active'),
  constraint ck_mentor_named check (not is_searchable or display_name is not null),
  constraint ck_mentor_text check ((display_name is null or length(btrim(display_name)) between 1 and 80)
    and (headline is null or length(headline) <= 120) and (bio is null or length(bio) <= 2000))
);
create index ix_mentor_skills on mentor_profile using gin (skill_term_ids) where is_searchable;
create index ix_mentor_hood on mentor_profile (tenant_id, home_neighbourhood_id) where is_searchable;

create table mentor_availability (
  id          uuid primary key,
  mentor_user_id uuid not null references mentor_profile(user_id) on delete cascade,
  day_of_week smallint not null,
  starts_at_local time not null,
  ends_at_local   time not null,
  effective_from date,
  effective_to   date,
  constraint ck_mentor_avail_dow check (day_of_week between 0 and 6),
  constraint ck_mentor_avail_order check (ends_at_local > starts_at_local)
);
create index ix_mentor_avail_user on mentor_availability (mentor_user_id, day_of_week);

-- ---------------------------------------------------------------------
-- Training
-- ---------------------------------------------------------------------
create table course (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  org_id        uuid references directory.organisation(id) on delete set null,
  slug          citext not null,
  title         text not null,
  summary       text,
  provider_name text,
  delivery      text not null default 'self_paced',
  hours         numeric(5,2),
  validity_months smallint,
  -- The county's badge for completing it (D135), made and awarded by Learning; the award
  -- remembers the completion (learning.badge_assertion.source_course_enrollment_id).
  badge_class_id uuid references learning.badge_class(id) on delete set null,
  status        text not null default 'draft',
  created_at    timestamptz not null default now(),
  -- When it was last changed, and first published (D130): a published course's units are fixed.
  updated_at    timestamptz not null default now(),
  published_at  timestamptz,
  constraint ux_course_slug unique (tenant_id, slug),
  constraint ck_course_delivery check (delivery in ('self_paced','live_virtual','in_person','blended')),
  constraint ck_course_status check (status in ('draft','published','retired')),
  constraint ck_course_text check (length(btrim(title)) between 1 and 120 and (summary is null or length(summary) <= 1000)),
  constraint ck_course_numbers check ((hours is null or hours between 0 and 999) and (validity_months is null or validity_months between 1 and 120)),
  constraint ck_course_published check (status = 'draft' or published_at is not null)
);

create table course_unit (
  id         uuid primary key,
  course_id  uuid not null references course(id) on delete cascade,
  sort_order smallint not null,
  title      text not null,
  body_md    text,
  media_id   uuid references platform.media_object(id),
  external_url text,
  minutes    smallint,
  constraint ux_course_unit_order unique (course_id, sort_order),
  constraint ck_course_unit_text check (length(btrim(title)) between 1 and 120 and (body_md is null or length(body_md) <= 8000)),
  constraint ck_course_unit_link check (external_url is null or external_url ~ '^https://'),
  constraint ck_course_unit_minutes check (minutes is null or minutes between 1 and 600)
);

create table course_enrollment (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  course_id   uuid not null references course(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  started_at  timestamptz not null default now(),
  completed_at timestamptz,
  score       numeric(5,2),
  certificate_media_id uuid references platform.media_object(id),
  expires_on  date,
  -- The last expiry notice sent (D136): for which expiry, and which, so each goes once.
  expiry_notice_for date,
  expiry_notice text,
  constraint ux_course_enrollment unique (course_id, user_id),
  constraint ck_course_expiry_notice check ((expiry_notice is null) = (expiry_notice_for is null)
    and (expiry_notice is null or expiry_notice in ('expiring','lapsed'))),
  constraint ck_course_score check (score is null or score between 0 and 100),
  constraint ck_course_expiry check (expires_on is null or completed_at is not null)
);
create index ix_course_enrollment_user on course_enrollment (user_id);
create index ix_course_enrollment_expiry on course_enrollment (tenant_id, expires_on)
  where completed_at is not null and expires_on is not null;

create table course_unit_progress (
  course_enrollment_id uuid not null references course_enrollment(id) on delete cascade,
  unit_id     uuid not null references course_unit(id) on delete cascade,
  completed_at timestamptz,
  constraint pk_course_unit_progress primary key (course_enrollment_id, unit_id)
);

-- Training a tenant requires before a mentor may be matched to youth.
create table training_requirement (
  tenant_id  uuid not null references platform.tenant(id) on delete cascade,
  applies_to text not null,
  course_id  uuid not null references course(id) on delete restrict,
  is_blocking boolean not null default true,
  grace_days smallint not null default 0,
  constraint ck_training_grace check (grace_days between 0 and 365),
  constraint pk_training_requirement primary key (tenant_id, applies_to, course_id),
  constraint ck_training_applies check (applies_to in ('mentor','staff','org_admin','field_collector','kiosk_operator'))
);

-- ---------------------------------------------------------------------
-- Curriculum library
-- ---------------------------------------------------------------------
-- An organisation's admins write a curriculum and submit it; the county's organisers vet it,
-- which publishes it, or ask for changes, or reject it (D134). author_org_id null is the
-- county's own. A vetted curriculum's content is fixed: organisations adopt what was vetted.
create table curriculum (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  slug        citext not null,
  title       text not null,
  summary     text,
  subject_term_ids uuid[] not null default '{}',
  age_min     smallint,
  age_max     smallint,
  total_hours numeric(6,2),
  session_count smallint not null default 0,
  licence     text not null default 'cc-by-nc-sa-4.0',
  author_org_id uuid references directory.organisation(id) on delete set null,
  review_state text not null default 'draft',
  review_note text,
  submitted_by uuid references identity.app_user(id),
  submitted_at timestamptz,
  reviewed_by uuid references identity.app_user(id),
  reviewed_at timestamptz,
  status      text not null default 'draft',
  published_at timestamptz,
  created_by  uuid references identity.app_user(id),
  created_at  timestamptz not null default now(),
  updated_at  timestamptz not null default now(),
  constraint ux_curriculum_slug unique (tenant_id, slug),
  constraint ck_curriculum_review check (review_state in ('draft','submitted','in_review','vetted','changes_requested','rejected')),
  constraint ck_curriculum_status check (status in ('draft','published','archived')),
  constraint ck_curriculum_published_vetted
    check (status <> 'published' or review_state = 'vetted'),
  -- Vetting publishes; an archived curriculum was vetted once.
  constraint ck_curriculum_vetted_live check ((review_state = 'vetted') = (status <> 'draft')),
  constraint ck_curriculum_published_at check ((published_at is null) = (status = 'draft')),
  constraint ck_curriculum_ages check ((age_min is null or age_min between 3 and 25)
    and (age_max is null or age_max between 3 and 25)
    and (age_min is null or age_max is null or age_min <= age_max)),
  constraint ck_curriculum_text check (length(btrim(title)) between 1 and 120
    and (summary is null or length(btrim(summary)) between 1 and 2000)
    and (review_note is null or length(btrim(review_note)) between 1 and 2000)),
  constraint ck_curriculum_licence check (licence in ('cc-by-4.0','cc-by-sa-4.0','cc-by-nc-4.0','cc-by-nc-sa-4.0')),
  constraint ck_curriculum_counts check (session_count between 0 and 20 and (total_hours is null or total_hours between 0 and 9999)),
  constraint ck_curriculum_submitted check ((submitted_at is null) = (submitted_by is null)),
  constraint ck_curriculum_reviewed check ((reviewed_at is null) = (reviewed_by is null))
);
create index ix_curriculum_subjects on curriculum using gin (subject_term_ids);
create index ix_curriculum_author on curriculum (author_org_id);
create index ix_curriculum_review on curriculum (submitted_at) where review_state in ('submitted','in_review');

create table curriculum_session (
  id            uuid primary key,
  curriculum_id uuid not null references curriculum(id) on delete cascade,
  sort_order    smallint not null,
  title         text not null,
  objectives_md text,
  plan_md       text,
  minutes       smallint,
  constraint ux_curriculum_session_order unique (curriculum_id, sort_order),
  constraint ck_curriculum_session_text check (length(btrim(title)) between 1 and 120
    and (objectives_md is null or length(objectives_md) <= 4000)
    and (plan_md is null or length(plan_md) <= 20000)),
  constraint ck_curriculum_session_minutes check (minutes is null or minutes between 1 and 600)
);

-- Links only for now (D134): media_id stays for uploads later.
create table curriculum_resource (
  id            uuid primary key,
  curriculum_id uuid not null references curriculum(id) on delete cascade,
  session_id    uuid references curriculum_session(id) on delete cascade,
  sort_order    smallint not null,
  label         text not null,
  media_id      uuid references platform.media_object(id),
  external_url  text,
  resource_kind text not null default 'handout',
  constraint ux_curriculum_resource_order unique (curriculum_id, sort_order),
  constraint ck_curriculum_resource_target check (media_id is not null or external_url is not null),
  constraint ck_curriculum_resource_link check (external_url is null or (external_url like 'https://%' and length(external_url) <= 2000)),
  constraint ck_curriculum_resource_label check (length(btrim(label)) between 1 and 120),
  constraint ck_curriculum_resource_kind check (resource_kind in ('handout','slides','video','worksheet','other'))
);

-- An organisation using a vetted curriculum, for one of its listings or in general (D134).
create table curriculum_adoption (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  curriculum_id uuid not null references curriculum(id) on delete restrict,
  org_id        uuid not null references directory.organisation(id) on delete cascade,
  listing_id    uuid references opportunity.listing(id) on delete set null,
  adopted_by    uuid references identity.app_user(id),
  adopted_at    timestamptz not null default now(),
  note          text,
  constraint ck_curriculum_adoption_note check (note is null or length(btrim(note)) between 1 and 1000)
);
create unique index ux_curriculum_adoption
  on curriculum_adoption (curriculum_id, org_id,
                          coalesce(listing_id, '00000000-0000-0000-0000-000000000000'::uuid));
create index ix_curriculum_adoption_org on curriculum_adoption (org_id);
create index ix_curriculum_adoption_listing on curriculum_adoption (listing_id) where listing_id is not null;

-- ---------------------------------------------------------------------
-- Gig board
-- ---------------------------------------------------------------------
create table gig (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  org_id        uuid not null references directory.organisation(id) on delete cascade,
  site_id       uuid references directory.site(id) on delete set null,
  listing_id    uuid references opportunity.listing(id) on delete set null,
  title         text not null,
  description   text not null,
  compensation_kind text not null,
  pay_rate_cents int,
  pay_unit      text,
  stipend_cents int,
  hours_per_week numeric(4,1),
  starts_on     date,
  ends_on       date,
  openings      smallint not null default 1,
  filled_count  smallint not null default 0,
  required_skill_term_ids uuid[] not null default '{}',
  required_clearances text[] not null default '{}',
  required_course_ids uuid[] not null default '{}',
  min_age       smallint not null default 18,
  is_virtual    boolean not null default false,
  neighbourhood_id uuid references platform.neighbourhood(id),
  status        text not null default 'draft',
  closes_at     timestamptz,
  created_by    uuid references identity.app_user(id),
  created_at    timestamptz not null default now(),
  -- When it was last changed (D131).
  updated_at    timestamptz not null default now(),
  constraint ck_gig_text check (length(btrim(title)) between 1 and 120 and length(btrim(description)) between 1 and 4000),
  constraint ck_gig_hours check (hours_per_week is null or hours_per_week between 0.5 and 60),
  constraint ck_gig_money check ((pay_rate_cents is null or pay_rate_cents between 0 and 100000000) and (stipend_cents is null or stipend_cents between 0 and 100000000)),
  constraint ck_gig_compensation check (compensation_kind in ('hourly','stipend','volunteer','course_credit')),
  constraint ck_gig_pay check (
    case compensation_kind
      when 'hourly'  then pay_rate_cents is not null and pay_unit = 'hour'
      when 'stipend' then stipend_cents is not null
      else true
    end),
  constraint ck_gig_pay_unit check (pay_unit is null or pay_unit in ('hour','session','week','month','project')),
  constraint ck_gig_status check (status in ('draft','open','paused','filled','closed','expired')),
  constraint ck_gig_openings check (openings > 0 and filled_count between 0 and openings),
  constraint ck_gig_dates check (ends_on is null or starts_on is null or ends_on >= starts_on),
  -- Anyone working directly with youth must be 18+.
  constraint ck_gig_min_age check (min_age >= 16)
);
create index ix_gig_open on gig (tenant_id, created_at desc) where status = 'open';
create index ix_gig_skills on gig using gin (required_skill_term_ids) where status = 'open';
create index ix_gig_org on gig (org_id);

create table gig_application (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  gig_id        uuid not null references gig(id) on delete cascade,
  mentor_user_id uuid not null references mentor_profile(user_id) on delete cascade,
  cover_note    text,
  match_score   numeric(5,2),
  match_explanation jsonb not null default '{}'::jsonb,
  state         text not null default 'submitted',
  applied_at    timestamptz not null default now(),
  decided_at    timestamptz,
  decided_by    uuid references identity.app_user(id),
  decision_note text,
  constraint ux_gig_application unique (gig_id, mentor_user_id),
  constraint ck_gig_application_text check ((cover_note is null or length(cover_note) <= 2000) and (decision_note is null or length(decision_note) <= 1000)),
  constraint ck_gig_application_score check (match_score is null or match_score between 0 and 100),
  constraint ck_gig_application_state check (state in
    ('submitted','shortlisted','interviewing','offered','accepted','declined','withdrawn','rejected'))
);
create index ix_gig_application_gig on gig_application (gig_id, state);
create index ix_gig_application_mentor on gig_application (mentor_user_id, applied_at desc);

comment on column gig_application.match_explanation is
  'Human-readable factor breakdown: skill overlap, distance band, schedule overlap, training currency. Shown to both sides. No sensitive attribute is an input.';

create table gig_assignment (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  gig_id        uuid not null references gig(id) on delete restrict,
  mentor_user_id uuid not null references identity.app_user(id) on delete restrict,
  org_id        uuid not null references directory.organisation(id) on delete restrict,
  application_id uuid references gig_application(id) on delete set null,
  started_on    date not null,
  ended_on      date,
  status        text not null default 'active',
  clearance_verified_at timestamptz,
  training_verified_at  timestamptz,
  -- Who started and ended it, and why it was suspended (D132).
  started_by    uuid references identity.app_user(id) on delete set null,
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  suspended_at  timestamptz,
  suspended_for text[] not null default '{}',
  ended_by      uuid references identity.app_user(id) on delete set null,
  end_note      text,
  constraint ck_gig_assignment_status check (status in ('active','completed','ended_early','suspended')),
  constraint ck_gig_assignment_dates check (ended_on is null or ended_on >= started_on),
  -- No assignment goes active without both gates recorded.
  constraint ck_gig_assignment_gates
    check (status <> 'active' or (clearance_verified_at is not null and training_verified_at is not null)),
  -- A suspended assignment says which gate failed; an ended one has its day (D132).
  constraint ck_gig_assignment_suspended
    check ((status = 'suspended') = (suspended_at is not null)
           and (status <> 'suspended' or cardinality(suspended_for) > 0)
           and suspended_for <@ array['clearance','training']),
  constraint ck_gig_assignment_ended check ((status in ('completed','ended_early')) = (ended_on is not null)),
  constraint ck_gig_assignment_note check (end_note is null or length(end_note) <= 1000)
);
-- One assignment per accepted application, and one running (active or suspended) per mentor and gig.
create unique index ux_gig_assignment_application on gig_assignment (application_id);
create unique index ux_gig_assignment_active on gig_assignment (gig_id, mentor_user_id)
  where status in ('active','suspended');
create index ix_gig_assignment_mentor on gig_assignment (mentor_user_id);
create index ix_gig_assignment_gig on gig_assignment (gig_id);
create index ix_gig_assignment_running on gig_assignment (tenant_id) where status = 'active';

-- Hours a mentor logs on an assignment (D133): pending until the organisation's staff approve or
-- reject them. A rejected entry keeps its reason until the mentor edits it, which submits it
-- again; an approved one is fixed.
create table hours_log (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  assignment_id uuid not null references gig_assignment(id) on delete cascade,
  worked_on     date not null,
  minutes       smallint not null,
  activity      text,
  note          text,
  submitted_at  timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  approved_by   uuid references identity.app_user(id),
  approved_at   timestamptz,
  rejected_by   uuid references identity.app_user(id),
  rejected_at   timestamptz,
  rejected_reason text,
  constraint ck_hours_minutes check (minutes between 1 and 960),
  constraint ck_hours_not_future check (worked_on <= (now() + interval '1 day')::date),
  constraint ck_hours_text check ((activity is null or char_length(activity) between 1 and 100)
                                  and (note is null or char_length(note) <= 1000)
                                  and (rejected_reason is null or char_length(rejected_reason) between 1 and 1000)),
  -- Approved, rejected (with who and why) or neither, never both.
  constraint ck_hours_approved check ((approved_at is null) = (approved_by is null)),
  constraint ck_hours_rejected check ((rejected_at is null) = (rejected_by is null) and (rejected_at is null) = (rejected_reason is null)),
  constraint ck_hours_decided check (approved_at is null or rejected_at is null)
);
-- One entry per day and activity on an assignment; an entry without an activity is the day's.
create unique index ux_hours_log_day on hours_log (assignment_id, worked_on, activity) nulls not distinct;
create index ix_hours_log_approval on hours_log (tenant_id, submitted_at) where approved_at is null and rejected_at is null;

-- ---------------------------------------------------------------------
-- db/schema/90-landscape.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 90 :: landscape
-- Community asset inventory, youth-led field collection (offline-first),
-- resident and youth surveys, census denominators, travel-time layers,
-- supply-vs-need analysis and opportunity-desert scoring.
-- =====================================================================
set search_path = landscape, public;

create table asset (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  asset_kind    text not null,
  name          text not null,
  operator_org_id uuid references directory.organisation(id) on delete set null,
  address_line1 text,
  locality      text,
  postal_code   text,
  location      geography(Point, 4326) not null,
  neighbourhood_id uuid references platform.neighbourhood(id),
  phone         text,
  website_url   text,
  status        text not null default 'proposed',
  confidence    text not null default 'unverified',
  source        text not null,
  source_ref    text,
  first_observed_at timestamptz,
  last_observed_at  timestamptz,
  verified_by   uuid references identity.app_user(id),
  verified_at   timestamptz,
  closed_at     timestamptz,
  -- Who entered or imported it, and an organiser's note on rejecting it (D137).
  created_by    uuid references identity.app_user(id),
  review_note   text,
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  constraint ck_asset_kind check (asset_kind in
    ('school','park','playground','library','rec_center','community_center','faith_site',
     'museum','pool','sports_field','makerspace','clinic','youth_center','transit_stop',
     'wifi_hotspot','food_site','other')),
  constraint ck_asset_status check (status in ('proposed','verified','rejected','duplicate','closed')),
  constraint ck_asset_confidence check (confidence in ('unverified','single_observation','corroborated','authoritative')),
  constraint ck_asset_source check (source in
    ('field_collection','open_data','partner_import','organiser_entry','osm','resident_report')),
  constraint ck_asset_verified check ((status = 'verified') = (verified_at is not null)),
  constraint ck_asset_closed check ((status = 'closed') = (closed_at is not null)),
  constraint ck_asset_text check (length(btrim(name)) between 1 and 200
    and (address_line1 is null or length(address_line1) <= 200)
    and (locality is null or length(locality) <= 100)
    and (postal_code is null or length(postal_code) <= 20)
    and (phone is null or length(phone) <= 40)
    and (website_url is null or (website_url ~ '^https?://' and length(website_url) <= 500))
    and (source_ref is null or length(source_ref) <= 200)
    and (review_note is null or length(btrim(review_note)) between 1 and 1000))
);
-- An import names each row by its source's reference, so importing again adds only the new (D137).
create unique index ux_asset_source_ref on asset (tenant_id, source, source_ref) where source_ref is not null;
create index ix_asset_location on asset using gist (location) where status = 'verified';
create index ix_asset_tenant_kind on asset (tenant_id, asset_kind) where status = 'verified';
create index ix_asset_review on asset (tenant_id, created_at) where status = 'proposed';
create index ix_asset_name_trgm on asset using gin (name gin_trgm_ops);
create trigger asset_touch before update on asset
  for each row execute function platform.touch_updated_at();

create table asset_feature (
  asset_id   uuid not null references asset(id) on delete cascade,
  term_id    uuid not null references platform.taxonomy_term(id) on delete restrict,
  value_text text,
  value_bool boolean,
  value_number numeric,
  observed_at timestamptz,
  constraint pk_asset_feature primary key (asset_id, term_id)
);

create table asset_photo (
  id          uuid primary key,
  asset_id    uuid not null references asset(id) on delete cascade,
  media_id    uuid not null references platform.media_object(id) on delete restrict,
  caption     text,
  taken_at    timestamptz,
  review_state text not null default 'pending',
  reviewed_by uuid references identity.app_user(id),
  reviewed_at timestamptz,
  reject_reason text,
  -- Who added it, and when (D137). A rejected photo is removed with its bytes, so rows are pending or approved.
  uploaded_by uuid references identity.app_user(id),
  created_at  timestamptz not null default now(),
  constraint ck_asset_photo_review check (review_state in ('pending','approved','rejected','redacted')),
  constraint ck_asset_photo_caption check (caption is null or length(btrim(caption)) between 1 and 300),
  constraint ck_asset_photo_reviewed check ((review_state = 'pending') = (reviewed_at is null)),
  constraint ux_asset_photo unique (asset_id, media_id)
);
create index ix_asset_photo_review on asset_photo (review_state) where review_state = 'pending';

comment on table asset_photo is
  'Field photographs are reviewed before they are visible. Review rejects any image containing identifiable people. GPS EXIF is stripped at upload (platform.media_object.exif_stripped_at); the intended coordinate is carried in field_observation, not in the file.';

create table asset_merge (
  id         uuid primary key,
  tenant_id  uuid not null references platform.tenant(id) on delete cascade,
  kept_asset_id   uuid not null references asset(id) on delete cascade,
  merged_asset_id uuid not null references asset(id) on delete cascade,
  merged_by  uuid references identity.app_user(id),
  merged_at  timestamptz not null default now(),
  constraint ck_asset_merge_distinct check (kept_asset_id <> merged_asset_id),
  -- An asset is merged into another once (D137).
  constraint ux_asset_merge_merged unique (merged_asset_id)
);

-- ---------------------------------------------------------------------
-- Field collection (MAPSCorps-style: trained youth and staff in the field)
-- ---------------------------------------------------------------------
create table field_campaign (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  name        text not null,
  protocol_md text,
  starts_on   date not null,
  ends_on     date,
  target_asset_kinds text[] not null default '{}',
  requires_photo boolean not null default false,
  min_collector_age smallint not null default 14,
  status      text not null default 'planning',
  created_by  uuid references identity.app_user(id),
  created_at  timestamptz not null default now(),
  updated_at  timestamptz not null default now(),
  constraint ck_field_campaign_status check (status in ('planning','active','paused','closed')),
  constraint ck_field_campaign_dates check (ends_on is null or ends_on >= starts_on),
  constraint ck_field_campaign_text check (length(btrim(name)) between 1 and 120
    and (protocol_md is null or length(protocol_md) <= 8000)),
  constraint ck_field_campaign_age check (min_collector_age between 13 and 99),
  constraint ck_field_campaign_kinds check (target_asset_kinds <@ array['school','park','playground','library','rec_center','community_center','faith_site','museum','pool','sports_field','makerspace','clinic','youth_center','transit_stop','wifi_hotspot','food_site','other']::text[])
);

create table field_assignment (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  campaign_id   uuid not null references field_campaign(id) on delete cascade,
  collector_user_id uuid not null references identity.app_user(id) on delete cascade,
  supervisor_user_id uuid references identity.app_user(id) on delete set null,
  area          geography(MultiPolygon, 4326),
  neighbourhood_id uuid references platform.neighbourhood(id),
  state         text not null default 'assigned',
  assigned_at   timestamptz not null default now(),
  completed_at  timestamptz,
  -- Who made it, when the collector first sent something and said it's done, and the
  -- organiser's note on sending it back (D138).
  assigned_by   uuid references identity.app_user(id),
  started_at    timestamptz,
  submitted_at  timestamptz,
  review_note   text,
  constraint ck_field_assignment_state check (state in ('assigned','in_progress','submitted','accepted','returned')),
  -- Youth never go out unsupervised in the data model either.
  constraint ck_field_assignment_supervisor check (state = 'assigned' or supervisor_user_id is not null),
  constraint ck_field_assignment_not_self check (supervisor_user_id is null or supervisor_user_id <> collector_user_id),
  constraint ck_field_assignment_note check (review_note is null or length(btrim(review_note)) between 1 and 1000),
  constraint ux_field_assignment_area unique (campaign_id, collector_user_id, neighbourhood_id)
);
create index ix_field_assignment_collector on field_assignment (collector_user_id, state);
create index ix_field_assignment_area on field_assignment using gist (area);

create table field_observation (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  campaign_id   uuid not null references field_campaign(id) on delete cascade,
  assignment_id uuid references field_assignment(id) on delete set null,
  collector_user_id uuid not null references identity.app_user(id) on delete restrict,
  asset_id      uuid references asset(id) on delete set null,
  observation_kind text not null,
  name_observed text,
  payload       jsonb not null default '{}'::jsonb,
  location      geography(Point, 4326) not null,
  accuracy_m    numeric(7,2),
  captured_at   timestamptz not null,
  device_id     text,
  client_record_id uuid,
  received_at   timestamptz not null default now(),
  review_state  text not null default 'pending',
  reviewed_by   uuid references identity.app_user(id),
  reviewed_at   timestamptz,
  review_note   text,
  -- What a collector recorded (D138): a new asset's kind, the features seen, a note, a photo.
  asset_kind    text,
  features      uuid[] not null default '{}',
  note          text,
  photo_media_id uuid references platform.media_object(id),
  constraint ck_field_obs_kind check (observation_kind in
    ('new_asset','confirm_asset','update_asset','asset_closed','duplicate','feature_note')),
  constraint ck_field_obs_asset_kind check (asset_kind is null or asset_kind in ('school','park','playground','library','rec_center','community_center','faith_site','museum','pool','sports_field','makerspace','clinic','youth_center','transit_stop','wifi_hotspot','food_site','other')),
  constraint ck_field_obs_new check (observation_kind <> 'new_asset' or (asset_kind is not null and name_observed is not null)),
  constraint ck_field_obs_existing check (observation_kind not in ('confirm_asset','asset_closed') or asset_id is not null or review_state <> 'pending'),
  constraint ck_field_obs_text check ((name_observed is null or length(btrim(name_observed)) between 1 and 200)
    and (note is null or length(btrim(note)) between 1 and 1000)
    and (review_note is null or length(btrim(review_note)) between 1 and 1000)),
  constraint ck_field_obs_reviewed check ((review_state = 'pending') = (reviewed_at is null)),
  constraint ck_field_obs_review check (review_state in ('pending','accepted','rejected','needs_followup')),
  constraint ck_field_obs_accuracy check (accuracy_m is null or accuracy_m >= 0)
);
create unique index ux_field_obs_client_record
  on field_observation (device_id, client_record_id)
  where client_record_id is not null;
create index ix_field_obs_queue on field_observation (tenant_id, received_at) where review_state = 'pending';
create index ix_field_obs_location on field_observation using gist (location);
create index ix_field_obs_collector on field_observation (collector_user_id, captured_at desc);

comment on column field_observation.location is
  'The location of the ASSET being recorded, captured at the moment the collector taps "record here". The platform does not log a collector''s track, idle position or route.';

-- ---------------------------------------------------------------------
-- Surveys
-- ---------------------------------------------------------------------
create table survey (
  id           uuid primary key,
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  survey_kind  text not null,
  title        text not null,
  intro_md     text,
  definition   jsonb not null,
  is_anonymous boolean not null default true,
  target_audience text not null default 'resident',
  org_id       uuid references directory.organisation(id) on delete cascade,
  listing_id   uuid references opportunity.listing(id) on delete cascade,
  opens_at     timestamptz,
  closes_at    timestamptz,
  status       text not null default 'draft',
  created_by   uuid references identity.app_user(id),
  created_at   timestamptz not null default now(),
  -- When it was last changed (D140).
  updated_at   timestamptz not null default now(),
  constraint ck_survey_text check (length(btrim(title)) between 1 and 200
    and (intro_md is null or length(intro_md) <= 4000)),
  constraint ck_survey_kind check (survey_kind in
    ('resident_needs','youth_voice','program_feedback','program_quality_self_assessment','outcome_followup')),
  constraint ck_survey_audience check (target_audience in ('resident','youth','guardian','staff','mentor')),
  constraint ck_survey_status check (status in ('draft','open','closed','archived')),
  constraint ck_survey_definition check (jsonb_typeof(definition -> 'questions') = 'array'),
  constraint ck_survey_window check (closes_at is null or opens_at is null or closes_at > opens_at),
  -- A youth survey is anonymous unless it is an outcome follow-up tied to
  -- an enrollment, which needs consent recorded separately.
  constraint ck_survey_youth_anonymous
    check (target_audience <> 'youth' or is_anonymous or survey_kind = 'outcome_followup')
);

create table survey_response (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  survey_id     uuid not null references survey(id) on delete cascade,
  respondent_user_id uuid references identity.app_user(id) on delete set null,
  respondent_token_hash bytea,
  neighbourhood_id uuid references platform.neighbourhood(id),
  age_band      text,
  locale        text,
  answers       jsonb not null default '{}'::jsonb,
  started_at    timestamptz not null default now(),
  submitted_at  timestamptz,
  constraint ck_survey_response_identity
    check (respondent_user_id is null or respondent_token_hash is null),
  -- The bands of identity.app_user from 13 up (D140): nobody younger answers a survey.
  constraint ck_survey_response_age_band check (age_band is null or age_band in ('13_14','15_17','18_24','adult')),
  constraint ck_survey_response_locale check (locale is null or length(locale) <= 20)
);
create index ix_survey_response_survey on survey_response (survey_id, submitted_at);
create unique index ux_survey_response_once
  on survey_response (survey_id, respondent_user_id)
  where respondent_user_id is not null;
-- A young person answers a youth survey once (D140), known only by a keyed hash of the survey and
-- their account: the response doesn't say who.
create unique index ux_survey_response_token
  on survey_response (survey_id, respondent_token_hash)
  where respondent_token_hash is not null;

create table survey_answer (
  response_id   uuid not null references survey_response(id) on delete cascade,
  question_key  text not null,
  value_text    text,
  value_number  numeric,
  value_bool    boolean,
  value_choices text[],
  constraint pk_survey_answer primary key (response_id, question_key),
  constraint ck_survey_answer_text check (value_text is null or length(value_text) <= 1000)
);
create index ix_survey_answer_key on survey_answer (question_key);

-- Barriers reported by residents: the demand-side half of the landscape.
create table reported_barrier (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  response_id   uuid references survey_response(id) on delete cascade,
  neighbourhood_id uuid references platform.neighbourhood(id),
  barrier_kind  text not null,
  severity      smallint,
  age_band      text,
  reported_at   timestamptz not null default now(),
  constraint ck_barrier_kind check (barrier_kind in
    ('cost','transportation','schedule','awareness','safety','language','accessibility',
     'capacity_full','documentation','childcare','trust','other')),
  constraint ck_barrier_severity check (severity is null or severity between 1 and 5)
);
create index ix_barrier_hood on reported_barrier (tenant_id, neighbourhood_id, barrier_kind);

-- ---------------------------------------------------------------------
-- Denominators and accessibility layers
-- ---------------------------------------------------------------------
create table census_denominator (
  tenant_id        uuid not null references platform.tenant(id) on delete cascade,
  neighbourhood_id uuid not null references platform.neighbourhood(id) on delete cascade,
  vintage_year     smallint not null,
  age_band         text not null,
  population       int not null,
  margin_of_error  int,
  source           text not null,
  loaded_at        timestamptz not null default now(),
  loaded_by        uuid references identity.app_user(id),
  constraint pk_census_denominator primary key (tenant_id, neighbourhood_id, vintage_year, age_band),
  constraint ck_census_population check (population >= 0),
  constraint ck_census_source check (source in ('acs5','decennial','pep','nces','state_ed','local_estimate')),
  -- D141: the census's own school-age bands, so no band is estimated; 5_17 is their sum.
  constraint ck_census_age_band check (age_band in ('5_9','10_14','15_17','5_17')),
  constraint ck_census_moe check (margin_of_error is null or margin_of_error >= 0),
  constraint ck_census_vintage check (vintage_year between 1990 and 2100)
);

create table transit_feed (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  agency_name text not null,
  -- Where the agency publishes it; an uploaded feed (D142) has none.
  feed_url    text,
  feed_sha256 bytea,
  valid_from  date,
  valid_to    date,
  loaded_at   timestamptz,
  loaded_by   uuid references identity.app_user(id),
  -- D142: the weekday whose service the timetable holds, and the trips running on it in the
  -- afternoon, gzipped (stops by position and coordinates, then each trip's stop times), so
  -- travel times can be worked out again each night without the original zip.
  service_date date,
  timetable   bytea,
  stop_count  int,
  trip_count  int,
  constraint ux_transit_feed unique (tenant_id, agency_name),
  constraint ck_transit_feed_dates check (valid_to is null or valid_from is null or valid_to >= valid_from),
  constraint ck_transit_feed_timetable check ((timetable is null) = (service_date is null))
);

create table transit_stop (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  feed_id     uuid not null references transit_feed(id) on delete cascade,
  gtfs_stop_id text not null,
  name        text not null,
  location    geography(Point, 4326) not null,
  is_wheelchair_boarding boolean,
  constraint ux_transit_stop unique (feed_id, gtfs_stop_id)
);
create index ix_transit_stop_location on transit_stop using gist (location);

-- Precomputed accessibility: origin is a neighbourhood centroid (or a
-- school), destination is a provider site. Kept as a table rather than
-- computed live because a transit isochrone is far too slow for search.
create table travel_time (
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  origin_kind  text not null,
  origin_id    uuid not null,
  site_id      uuid not null references directory.site(id) on delete cascade,
  mode         text not null,
  minutes      smallint not null,
  transfers    smallint,
  departure_band text not null default 'weekday_pm',
  computed_at  timestamptz not null default now(),
  constraint pk_travel_time primary key (tenant_id, origin_kind, origin_id, site_id, mode, departure_band),
  constraint ck_travel_origin_kind check (origin_kind in ('neighbourhood','school')),
  constraint ck_travel_mode check (mode in ('walk','transit','bike','drive')),
  constraint ck_travel_minutes check (minutes between 0 and 600),
  constraint ck_travel_band check (departure_band in ('weekday_am','weekday_pm','weekday_evening','saturday'))
);
create index ix_travel_time_site on travel_time (site_id, mode, minutes);

-- ---------------------------------------------------------------------
-- Analysis outputs. Recomputed nightly; every row carries the inputs so
-- a civic user can see why a neighbourhood scored as it did.
-- ---------------------------------------------------------------------
create table supply_metric (
  id               bigint generated always as identity primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete cascade,
  neighbourhood_id uuid not null references platform.neighbourhood(id) on delete cascade,
  as_of_date       date not null,
  age_band         text not null,
  category_term_id uuid references platform.taxonomy_term(id) on delete cascade,
  program_count    int not null default 0,
  seat_count       int not null default 0,
  free_seat_count  int not null default 0,
  youth_population int,
  seats_per_1000   numeric(10,2),
  median_cost_cents int,
  transit_reachable_seat_count int,
  reachable_per_1000 numeric(10,2),
  computed_at      timestamptz not null default now(),
  constraint ck_supply_age_band check (age_band in ('5_9','10_14','15_17','5_17')),
  constraint ck_supply_counts check (program_count >= 0 and seat_count >= 0 and free_seat_count between 0 and seat_count)
);
-- PRIMARY KEY cannot carry an expression, and "all categories" rows need a
-- NULL category, so natural uniqueness is an index.
create unique index ux_supply_metric
  on supply_metric (tenant_id, neighbourhood_id, as_of_date, age_band,
                    coalesce(category_term_id, '00000000-0000-0000-0000-000000000000'::uuid));
create index ix_supply_metric_latest on supply_metric (tenant_id, as_of_date desc, age_band);

create table opportunity_desert (
  tenant_id        uuid not null references platform.tenant(id) on delete cascade,
  neighbourhood_id uuid not null references platform.neighbourhood(id) on delete cascade,
  as_of_date       date not null,
  age_band         text not null,
  score            numeric(6,3) not null,
  rank_in_tenant   int,
  drivers          jsonb not null default '{}'::jsonb,
  constraint pk_opportunity_desert primary key (tenant_id, neighbourhood_id, as_of_date, age_band),
  constraint ck_desert_score check (score between 0 and 100),
  constraint ck_desert_age_band check (age_band in ('5_9','10_14','15_17','5_17'))
);

comment on column supply_metric.transit_reachable_seat_count is
  'D142: seats at sites reached from the neighbourhood''s centre within 45 minutes on foot or by transit, leaving between 3 and 4 pm on a weekday, wherever the sites are. Null when the neighbourhood has no centre.';

comment on column opportunity_desert.drivers is
  'The factor contributions that produced the score (supply per 1000, transit reach, cost coverage, age-band gaps, reported barriers). Published alongside the score so the number is arguable rather than oracular.';

-- ---------------------------------------------------------------------
-- db/schema/95-analytics.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 95 :: analytics
-- Nightly rollups, dashboard facts, small-cell suppression, and the
-- de-identified research export pipeline.
--
-- Rule: no table in this schema holds a direct identifier. Youth appear
-- only as a per-tenant pseudonym (youth_key) that is a keyed HMAC of the
-- user id, rotated per export. Dashboards read the suppressed views in
-- analytics.v_*, never the fact tables.
-- =====================================================================
set search_path = analytics, public;

create table youth_pseudonym (
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  youth_key   bytea not null,
  key_version smallint not null default 1,
  created_at  timestamptz not null default now(),
  constraint pk_youth_pseudonym primary key (tenant_id, user_id),
  constraint ux_youth_pseudonym_key unique (tenant_id, youth_key, key_version)
);

create table participation_daily (
  tenant_id        uuid not null references platform.tenant(id) on delete cascade,
  activity_date    date not null,
  org_id           uuid,
  listing_id       uuid,
  neighbourhood_id uuid,
  category_term_id uuid,
  age_band         text not null,
  modality         text,
  youth_count      int not null default 0,
  session_count    int not null default 0,
  attendance_minutes bigint not null default 0,
  present_count    int not null default 0,
  absent_count     int not null default 0,
  computed_at      timestamptz not null default now(),
  constraint ck_participation_daily_counts check (youth_count >= 0 and present_count >= 0)
) partition by range (activity_date);
create table participation_daily_default partition of participation_daily default;
create index ix_participation_daily_tenant
  on participation_daily_default (tenant_id, activity_date desc);

-- Distinct-youth counting across arbitrary slices needs a sketch, not a
-- sum of per-slice counts. HLL would be ideal; without the extension we
-- keep an exact roster of pseudonyms per slice-day and count distinct.
create table participation_youth_day (
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  activity_date date not null,
  youth_key     bytea not null,
  org_id        uuid,
  listing_id    uuid,
  neighbourhood_id uuid,
  category_term_id uuid,
  age_band      text not null,
  -- D146: the times they were there that day, and for how long. Only days they were there are kept.
  present_count int not null default 0,
  attendance_minutes int not null default 0,
  constraint pk_participation_youth_day
    primary key (tenant_id, activity_date, youth_key, listing_id)
) partition by range (activity_date);
create table participation_youth_day_default partition of participation_youth_day default;

create table seat_utilisation_daily (
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  as_of_date    date not null,
  listing_id    uuid not null,
  org_id        uuid not null,
  neighbourhood_id uuid,
  -- D144: the listing's category, so seats break down as participation does.
  category_term_id uuid,
  capacity      int not null,
  seats_filled  int not null,
  waitlist_depth int not null default 0,
  computed_at   timestamptz not null default now(),
  fill_rate     numeric(5,4) generated always as
                  (case when capacity > 0 then seats_filled::numeric / capacity else null end) stored,
  constraint pk_seat_utilisation primary key (tenant_id, as_of_date, listing_id)
);
create index ix_seat_utilisation_date on seat_utilisation_daily (tenant_id, as_of_date desc);

-- Unmet demand: zero-result searches plus waitlist pressure, by slice.
create table demand_gap_daily (
  id               bigint generated always as identity primary key,
  tenant_id        uuid not null references platform.tenant(id) on delete cascade,
  as_of_date       date not null,
  neighbourhood_id uuid,
  category_term_id uuid,
  age_band         text,
  zero_result_searches int not null default 0,
  total_searches   int not null default 0,
  waitlisted_youth int not null default 0,
  unfilled_seats   int not null default 0,
  top_missing_terms text[] not null default '{}'
);
create unique index ux_demand_gap
  on demand_gap_daily (tenant_id, as_of_date,
                       coalesce(neighbourhood_id, '00000000-0000-0000-0000-000000000000'::uuid),
                       coalesce(category_term_id, '00000000-0000-0000-0000-000000000000'::uuid),
                       coalesce(age_band, '*'));
create index ix_demand_gap_date on demand_gap_daily (tenant_id, as_of_date desc);

create table retention_cohort (
  id            bigint generated always as identity primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  cohort_season text not null,
  age_band      text not null,
  neighbourhood_id uuid,
  cohort_size   int not null,
  returned_next_season int not null default 0,
  returned_same_org int not null default 0,
  returned_within_year int not null default 0,
  computed_at   timestamptz not null default now(),
  constraint ck_retention_sizes check (returned_next_season <= cohort_size)
);
create unique index ux_retention_cohort
  on retention_cohort (tenant_id, cohort_season, age_band,
                       coalesce(neighbourhood_id, '00000000-0000-0000-0000-000000000000'::uuid));

create table badge_metric_daily (
  tenant_id      uuid not null references platform.tenant(id) on delete cascade,
  as_of_date     date not null,
  badge_class_id uuid not null,
  issued_count   int not null default 0,
  revoked_count  int not null default 0,
  distinct_recipients int not null default 0,
  constraint pk_badge_metric primary key (tenant_id, as_of_date, badge_class_id)
);

-- ---------------------------------------------------------------------
-- Suppression.
--
-- Every aggregate the platform shows passes through analytics.suppress(),
-- which returns NULL below the tenant's threshold. Complementary
-- suppression (hiding one extra cell in a row whose total would otherwise
-- let a reader subtract back to a suppressed cell) is applied by the
-- reporting layer using analytics.needs_complementary().
-- ---------------------------------------------------------------------
create table suppression_policy (
  tenant_id       uuid not null references platform.tenant(id) on delete cascade,
  metric_family   text not null,
  min_cell_size   smallint not null,
  apply_complementary boolean not null default true,
  updated_at      timestamptz not null default now(),
  constraint pk_suppression_policy primary key (tenant_id, metric_family),
  constraint ck_suppression_min check (min_cell_size >= 5),
  constraint ck_suppression_family check (metric_family in
    ('participation','attendance','demand','retention','badges','survey','workforce'))
);

create or replace function analytics.min_cell(p_tenant uuid, p_family text)
  returns smallint language sql stable parallel safe as $fn$
  select coalesce(
    (select min_cell_size from analytics.suppression_policy
      where tenant_id = p_tenant and metric_family = p_family),
    (select min_cell_size from platform.tenant where id = p_tenant),
    10)::smallint
$fn$;

create or replace function analytics.suppress(p_value bigint, p_threshold smallint)
  returns bigint language sql immutable parallel safe as $fn$
  select case when p_value is null then null
              when p_value = 0 then 0
              when p_value < p_threshold then null
              else p_value end
$fn$;

comment on function analytics.suppress(bigint, smallint) is
  'Zero is published (a true absence of service is the point of the dashboard); 1..threshold-1 is suppressed.';

-- Dashboard-facing view. Civic and funder roles are granted this, never
-- the underlying fact tables.
create or replace view analytics.v_participation_by_neighbourhood as
select pd.tenant_id,
       pd.activity_date,
       pd.neighbourhood_id,
       pd.age_band,
       pd.category_term_id,
       analytics.suppress(sum(pd.youth_count)::bigint,
                          analytics.min_cell(pd.tenant_id, 'participation')) as youth_count,
       analytics.suppress(sum(pd.present_count)::bigint,
                          analytics.min_cell(pd.tenant_id, 'attendance'))    as present_count,
       sum(pd.session_count)                                                 as session_count
from analytics.participation_daily pd
group by pd.tenant_id, pd.activity_date, pd.neighbourhood_id, pd.age_band, pd.category_term_id;

create or replace view analytics.v_demand_gap as
select dg.tenant_id,
       dg.as_of_date,
       dg.neighbourhood_id,
       dg.category_term_id,
       dg.age_band,
       dg.zero_result_searches,
       dg.total_searches,
       analytics.suppress(dg.waitlisted_youth::bigint,
                          analytics.min_cell(dg.tenant_id, 'demand')) as waitlisted_youth,
       dg.unfilled_seats
from analytics.demand_gap_daily dg;

-- ---------------------------------------------------------------------
-- Research export. Approval is a workflow, not a flag: a request needs a
-- named approver, a stated purpose and a k-anonymity parameter, and the
-- artifact expires.
-- ---------------------------------------------------------------------
create table research_export (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  requested_by  uuid not null references identity.app_user(id) on delete restrict,
  purpose       text not null,
  spec          jsonb not null,
  k_anonymity   smallint not null default 10,
  generalisation jsonb not null default '{}'::jsonb,
  state         text not null default 'requested',
  approved_by   uuid references identity.app_user(id),
  approved_at   timestamptz,
  dua_reference text,
  media_id      uuid references platform.media_object(id),
  row_count     int,
  suppressed_cell_count int,
  created_at    timestamptz not null default now(),
  expires_at    timestamptz,
  revoked_at    timestamptz,
  -- D146: who decided, when, and why (a rejection needs a reason); the finished extract itself,
  -- a zip of the CSV and its README, kept here while it's available and cleared when it isn't.
  decided_by    uuid references identity.app_user(id),
  decided_at    timestamptz,
  decision_note text,
  artifact      bytea,
  generated_at  timestamptz,
  constraint ck_research_k_max check (k_anonymity <= 50),
  constraint ck_research_artifact check ((artifact is not null) = (state = 'available')),
  constraint ck_research_rejected check (state <> 'rejected' or (decision_note is not null and decided_by is not null)),
  constraint ck_research_state check (state in
    ('requested','approved','generating','available','expired','revoked','rejected')),
  constraint ck_research_k check (k_anonymity >= 5),
  constraint ck_research_approval check (state not in ('approved','generating','available')
                                         or (approved_by is not null and dua_reference is not null)),
  constraint ck_research_purpose check (length(btrim(purpose)) >= 40)
);
create index ix_research_export_state on research_export (tenant_id, state);

comment on constraint ck_research_purpose on research_export is
  'A one-word purpose is not a purpose. Forty characters forces a sentence that an IRB or a parent could read.';

create table report_run (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  report_key  text not null,
  requested_by uuid references identity.app_user(id),
  scope       jsonb not null default '{}'::jsonb,
  format      text not null,
  state       text not null default 'queued',
  media_id    uuid references platform.media_object(id),
  row_count   int,
  suppressed_cell_count int,
  started_at  timestamptz,
  completed_at timestamptz,
  expires_at  timestamptz,
  error       text,
  constraint ck_report_run_format check (format in ('pdf','xlsx','csv','json')),
  constraint ck_report_run_state check (state in ('queued','running','available','failed','expired'))
);
create index ix_report_run_tenant on report_run (tenant_id, report_key, completed_at desc);

-- ---------------------------------------------------------------------
-- db/schema/96-notify.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 96 :: notify
-- Templates, in-app notifications, multi-channel delivery with a
-- provider-agnostic record, per-kind preferences, push devices.
--
-- Channel rules enforced here: SMS and push carry no detail, only a
-- prompt and a deep link. Nothing identifying a youth leaves the app
-- over SMS or email body.
-- =====================================================================
set search_path = notify, public;

create table template (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  template_key text not null,
  locale      text not null,
  channel     text not null,
  subject     text,
  body        text not null,
  version     int not null default 1,
  is_active   boolean not null default true,
  updated_at  timestamptz not null default now(),
  constraint ux_template unique (tenant_id, template_key, locale, channel, version),
  constraint ck_template_channel check (channel in ('email','sms','push','in_app')),
  constraint ck_template_subject check (channel <> 'email' or subject is not null),
  -- SMS bodies are capped and must not interpolate a youth name.
  constraint ck_template_sms_length check (channel <> 'sms' or length(body) <= 320),
  constraint ck_template_sms_no_youth_name
    check (channel <> 'sms' or body not like '%{{youth_%')
);
create unique index ux_template_active
  on template (tenant_id, template_key, locale, channel) where is_active;

create table notification (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  user_id       uuid not null references identity.app_user(id) on delete cascade,
  notification_kind text not null,
  title         text not null,
  body          text,
  deep_link     text,
  payload       jsonb not null default '{}'::jsonb,
  priority      text not null default 'normal',
  created_at    timestamptz not null default now(),
  read_at       timestamptz,
  dismissed_at  timestamptz,
  expires_at    timestamptz,
  constraint ck_notification_kind check (notification_kind in
    ('deadline_reminder','session_reminder','saved_item_update','application_decision',
     'waitlist_offer','new_message','space_activity','badge_awarded','playlist_progress',
     'gig_match','gig_decision','moderation_outcome','consent_request','report_ready',
     'listing_approved','listing_changes_requested','clearance_expiring','work_reviewed',
     'showcase_request','curriculum_decision','curriculum_submitted',
     'training_expiring','hours_waiting','district_agreement','subject_request','security_incident','security_notice','system')),
  constraint ck_notification_priority check (priority in ('low','normal','high','urgent'))
);
create index ix_notification_inbox on notification (user_id, created_at desc)
  where read_at is null and dismissed_at is null;
create index ix_notification_sweep on notification (expires_at) where expires_at is not null;

create table preference (
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  notification_kind text not null,
  channel     text not null,
  is_enabled  boolean not null default true,
  quiet_from_local time,
  quiet_to_local   time,
  constraint pk_preference primary key (user_id, notification_kind, channel),
  constraint ck_preference_channel check (channel in ('email','sms','push','in_app'))
);

create table push_device (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  platform_kind text not null,
  token_hash  bytea not null,
  token_enc   bytea not null,
  app_version text,
  os_version  text,
  locale      text,
  registered_at timestamptz not null default now(),
  last_seen_at  timestamptz,
  revoked_at  timestamptz,
  constraint ux_push_device_token unique (token_hash),
  constraint ck_push_platform check (platform_kind in ('ios','android','web'))
);
create index ix_push_device_user on push_device (user_id) where revoked_at is null;

create table phone_verification (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  phone_blind_index bytea not null,
  code_hash   bytea not null,
  attempts    smallint not null default 0,
  sent_at     timestamptz not null default now(),
  expires_at  timestamptz not null,
  verified_at timestamptz,
  constraint ck_phone_verification_attempts check (attempts <= 5),
  constraint ck_phone_verification_window check (expires_at > sent_at)
);
create index ix_phone_verification_user on phone_verification (user_id, sent_at desc);

create table delivery (
  id              uuid primary key,
  tenant_id       uuid not null references platform.tenant(id) on delete cascade,
  notification_id uuid references notification(id) on delete set null,
  user_id         uuid references identity.app_user(id) on delete set null,
  channel         text not null,
  template_key    text,
  locale          text,
  -- The destination is never stored in clear: we keep a hash for
  -- deduplication, suppression lists and bounce handling.
  address_hash    bytea not null,
  provider        text not null,
  provider_ref    text,
  state           text not null default 'queued',
  attempts        smallint not null default 0,
  queued_at       timestamptz not null default now(),
  sent_at         timestamptz,
  delivered_at    timestamptz,
  failed_at       timestamptz,
  error_code      text,
  constraint ck_delivery_channel check (channel in ('email','sms','push','in_app')),
  constraint ck_delivery_state check (state in
    ('queued','sending','sent','delivered','bounced','failed','suppressed','cancelled'))
);
create index ix_delivery_pending on delivery (queued_at) where state in ('queued','sending');
create index ix_delivery_notification on delivery (notification_id);
create index ix_delivery_address on delivery (tenant_id, address_hash, queued_at desc);

create table suppression_list (
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  channel      text not null,
  address_hash bytea not null,
  reason       text not null,
  added_at     timestamptz not null default now(),
  constraint pk_suppression_list primary key (tenant_id, channel, address_hash),
  constraint ck_suppression_reason check (reason in
    ('hard_bounce','complaint','unsubscribe','stop_reply','invalid','guardian_request'))
);

create table broadcast (
  id           uuid primary key,
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  org_id       uuid not null references directory.organisation(id) on delete cascade,
  -- By id, not a foreign key: Notifications sits below Opportunities in the module order (D70).
  listing_id   uuid,
  sent_by      uuid not null references identity.app_user(id) on delete restrict,
  audience     text not null,
  subject      text,
  body         text not null,
  channels     text[] not null default '{in_app}',
  recipient_count int not null default 0,
  state        text not null default 'draft',
  scheduled_for timestamptz,
  sent_at      timestamptz,
  constraint ck_broadcast_audience check (audience in
    ('enrolled_families','waitlisted_families','applicants','staff','mentors','space_members')),
  constraint ck_broadcast_state check (state in ('draft','scheduled','sending','sent','cancelled','failed')),
  constraint ck_broadcast_channels check (channels <@ array['in_app','email','sms','push'])
);
create index ix_broadcast_org on broadcast (org_id, sent_at desc);

-- ---------------------------------------------------------------------
-- db/schema/97-integration.sql
-- ---------------------------------------------------------------------

-- =====================================================================
-- BrightTime :: 97 :: integration
-- District rostering (OneRoster / Ed-Fi), SSO (Clever / ClassLink),
-- HSDS and CSV import, widget embeds, public API request accounting.
--
-- Every district connection is DISABLED by default and cannot be enabled
-- without a recorded data-sharing agreement. ck_district_enabled_needs_dpa
-- makes that a constraint rather than a policy document.
-- =====================================================================
set search_path = integration, public;

create table district_connection (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  district_id   uuid references platform.school_district(id) on delete set null,
  provider      text not null,
  display_name  text not null,
  base_url      text,
  credential_ref text,
  scopes        text[] not null default '{}',
  is_enabled    boolean not null default false,
  dpa_reference text,
  dpa_signed_on date,
  dpa_expires_on date,
  data_elements text[] not null default '{}',
  purpose       text,
  sync_cron     text,
  last_sync_at  timestamptz,
  last_sync_state text,
  -- When everything the connection held about students was last removed (D161).
  data_purged_at timestamptz,
  created_at    timestamptz not null default now(),
  -- D158: who recorded it and who last changed it, who switched it on, and why it went off.
  created_by    uuid,
  updated_at    timestamptz not null default now(),
  updated_by    uuid,
  enabled_at    timestamptz,
  enabled_by    uuid,
  switched_off_at timestamptz,
  switched_off_reason text,
  -- D165: who at the district is told of a breach involving its students' data. Required to switch on.
  privacy_contact_name  text,
  privacy_contact_email text,
  -- D166: the Ed-Fi API Profile the district set up to expose only the agreed fields. Every read asks for it.
  api_profile   text,
  -- D170: a file server's SSH host key, as its SHA-256 fingerprint (ssh-keygen -l). Required to switch on.
  host_key      text,
  constraint ck_district_name check (length(btrim(display_name)) between 1 and 120),
  constraint ck_district_purpose check (purpose is null or length(btrim(purpose)) between 20 and 2000),
  constraint ck_district_dpa_reference check (dpa_reference is null or length(btrim(dpa_reference)) between 1 and 200),
  constraint ck_district_dpa_dates check (dpa_expires_on is null or dpa_signed_on is null or dpa_expires_on > dpa_signed_on),
  -- Four eyes (D158): whoever last changed the agreement can't be the one who switches it on.
  constraint ck_district_enabled_by_another
    check (not is_enabled or (enabled_by is not null and enabled_at is not null and enabled_by is distinct from updated_by)),
  constraint ck_district_switched_off_reason
    check (switched_off_reason is null or switched_off_reason in ('organiser','changed','agreement_lapsed')),
  constraint ck_district_provider check (provider in ('oneroster','edfi','clever','classlink','csv_sftp')),
  -- A name in the vault, never the secret itself (D160).
  constraint ck_district_credential_ref check (credential_ref is null or credential_ref ~ '^[a-z0-9][a-z0-9._-]{0,79}$'),
  constraint ck_district_last_sync_state
    check (last_sync_state is null or last_sync_state in ('running','succeeded','partial','failed','cancelled')),
  constraint ck_district_enabled_needs_dpa
    check (not is_enabled or (dpa_reference is not null
                              and dpa_signed_on is not null
                              and (dpa_expires_on is null or dpa_expires_on > current_date)
                              and purpose is not null
                              and cardinality(data_elements) > 0)),
  constraint ck_district_privacy_contact
    check ((privacy_contact_name is null) = (privacy_contact_email is null)
           and (privacy_contact_name is null or length(btrim(privacy_contact_name)) between 1 and 120)
           and (privacy_contact_email is null or (length(privacy_contact_email) <= 254 and privacy_contact_email ~ '^[^@\s]+@[^@\s]+\.[^@\s]+$'))),
  constraint ck_district_enabled_needs_contact check (not is_enabled or privacy_contact_email is not null),
  constraint ck_district_api_profile
    check (api_profile is null or (provider = 'edfi' and api_profile ~ '^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$')),
  constraint ck_district_host_key
    check (host_key is null or (provider = 'csv_sftp' and host_key ~ '^SHA256:[A-Za-z0-9+/]{43}$')),
  constraint ck_district_enabled_needs_host_key check (not is_enabled or provider <> 'csv_sftp' or host_key is not null),
  -- The connection may only request elements we have a lawful basis for.
  constraint ck_district_data_elements
    check (data_elements <@ array['student_id','first_name','last_name','grade','school',
                                  'date_of_birth','guardian_email','guardian_phone','enrollment_status'])
);
create unique index ux_district_connection on district_connection (tenant_id, provider, coalesce(district_id, '00000000-0000-0000-0000-000000000000'::uuid));

comment on column district_connection.data_elements is
  'Explicit allowlist of fields the connector may read. The sync job rejects any payload field not named here rather than storing it, so a district widening its feed cannot widen our collection.';

create table roster_sync_run (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  connection_id uuid not null references district_connection(id) on delete cascade,
  started_at    timestamptz not null default now(),
  completed_at  timestamptz,
  state         text not null default 'running',
  records_read  int not null default 0,
  records_applied int not null default 0,
  records_rejected int not null default 0,
  fields_dropped text[] not null default '{}',
  error         text,
  -- D160: who asked for it (null for the nightly run), and how each student came out.
  requested_by  uuid,
  records_matched int not null default 0,
  records_unmatched int not null default 0,
  records_ambiguous int not null default 0,
  records_inactive int not null default 0,
  constraint ck_roster_sync_state check (state in ('running','succeeded','partial','failed','cancelled')),
  constraint ck_roster_sync_error check (error is null or error ~ '^[a-z][a-z0-9_.]{0,79}$'),
  constraint ck_roster_sync_counts check (
    records_read >= 0 and records_applied >= 0 and records_rejected >= 0 and records_matched >= 0
    and records_unmatched >= 0 and records_ambiguous >= 0 and records_inactive >= 0
    and records_matched + records_unmatched + records_ambiguous + records_inactive <= records_read)
);

comment on column roster_sync_run.error is
  'A code (oneroster.token, oneroster.http_401 and so on), never a message from the district: nothing it sends is stored.';
create index ix_roster_sync_connection on roster_sync_run (connection_id, started_at desc);

create table external_identity_map (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  connection_id uuid not null references district_connection(id) on delete cascade,
  entity_kind   text not null,
  external_id_hash bytea not null,
  internal_id   uuid not null,
  first_seen_at timestamptz not null default now(),
  last_seen_at  timestamptz not null default now(),
  constraint ux_external_identity unique (connection_id, entity_kind, external_id_hash),
  constraint ck_external_entity_kind check (entity_kind in
    ('student','guardian','teacher','school','class','term','enrollment'))
);
create index ix_external_identity_internal on external_identity_map (internal_id);

comment on column external_identity_map.external_id_hash is
  'The district student identifier is stored only as a keyed hash. We can match a returning student without holding a reusable state student ID.';

create table import_run (
  id           uuid primary key,
  tenant_id    uuid not null references platform.tenant(id) on delete cascade,
  org_id       uuid references directory.organisation(id) on delete cascade,
  import_kind  text not null,
  source_media_id uuid references platform.media_object(id),
  source_url   text,
  submitted_by uuid references identity.app_user(id),
  state        text not null default 'uploaded',
  dry_run      boolean not null default true,
  row_count    int not null default 0,
  created_count int not null default 0,
  updated_count int not null default 0,
  error_count  int not null default 0,
  started_at   timestamptz,
  completed_at timestamptz,
  constraint ck_import_kind check (import_kind in
    ('listing_csv','hsds_json','hsds_csv_zip','organisation_csv','asset_csv','roster_csv')),
  constraint ck_import_state check (state in
    ('uploaded','validating','validated','applying','applied','failed','cancelled'))
);
create index ix_import_run_org on import_run (org_id, created_count);

create table import_row_error (
  id          bigint generated always as identity primary key,
  import_run_id uuid not null references import_run(id) on delete cascade,
  row_number  int not null,
  column_name text,
  error_code  text not null,
  message     text not null,
  raw_value   text
);
create index ix_import_row_error_run on import_row_error (import_run_id, row_number);

create table widget_config (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  api_client_id uuid not null references platform.api_client(id) on delete cascade,
  widget_key    citext not null,
  label         text not null,
  widget_kind   text not null,
  preset_filters jsonb not null default '{}'::jsonb,
  theme         jsonb not null default '{}'::jsonb,
  allowed_origins text[] not null default '{}',
  is_enabled    boolean not null default true,
  created_at    timestamptz not null default now(),
  -- D150: who made it and when it last changed.
  created_by    uuid,
  updated_at    timestamptz not null default now(),
  constraint ux_widget_key unique (tenant_id, widget_key),
  constraint ck_widget_key check (widget_key ~ '^w[0-9a-f]{12}$'),
  constraint ck_widget_label check (length(btrim(label)) between 1 and 120),
  constraint ck_widget_kind check (widget_kind in ('search','collection','map','calendar','single_listing')),
  constraint ck_widget_origins check (cardinality(allowed_origins) > 0)
);

create table api_request_metric (
  id            bigint generated always as identity primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  api_client_id uuid references platform.api_client(id) on delete cascade,
  window_start  timestamptz not null,
  endpoint      text not null,
  status_class  smallint not null,
  request_count int not null default 0,
  p95_ms        int,
  -- D149: the class (2, 3, 4, 5), with too-many-requests (429) kept apart from the other 4xx.
  constraint ck_api_request_metric_status check (status_class in (2, 3, 4, 5, 429))
);
create unique index ux_api_request_metric
  on api_request_metric (tenant_id,
                         coalesce(api_client_id, '00000000-0000-0000-0000-000000000000'::uuid),
                         window_start, endpoint, status_class);
create index ix_api_request_metric_window on api_request_metric (tenant_id, window_start desc);

-- ---------------------------------------------------------------------
-- Security incidents (D165): a breach or suspected breach, the clock the county's student-privacy
-- pack sets for telling each district whose students' data is involved (7 days from discovery
-- under ny-ed-law-2d), and the notices to districts and families, each written by one person and
-- approved by another before it goes out.
-- ---------------------------------------------------------------------
create table security_incident (
  id            uuid primary key,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  title         text not null,
  summary       text not null,
  data_elements text[] not null default '{}',
  discovered_at timestamptz not null,
  occurred_from timestamptz,
  occurred_to   timestamptz,
  notify_within_days smallint not null,
  state         text not null default 'open',
  opened_by     uuid not null references identity.app_user(id),
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  updated_by    uuid not null references identity.app_user(id),
  closed_at     timestamptz,
  closed_by     uuid references identity.app_user(id),
  close_note    text,
  constraint ck_incident_title check (length(btrim(title)) between 5 and 200),
  constraint ck_incident_summary check (length(btrim(summary)) between 20 and 4000),
  constraint ck_incident_state check (state in ('open','closed')),
  constraint ck_incident_closed
    check ((state = 'closed') = (closed_at is not null) and (closed_at is null) = (closed_by is null)
           and (state <> 'closed' or length(btrim(close_note)) between 5 and 2000)),
  constraint ck_incident_window check (occurred_to is null or occurred_from is null or occurred_to >= occurred_from),
  constraint ck_incident_days check (notify_within_days between 1 and 60),
  constraint ck_incident_elements
    check (data_elements <@ array['names','contact','date_of_birth','school','attendance','health',
                                  'photos','messages','account','payment','other'])
);
create index ix_incident_open on security_incident (tenant_id, discovered_at desc) where state = 'open';

-- The districts told: who to write to as it was when added, and when and how they were told.
create table security_incident_district (
  incident_id   uuid not null references security_incident(id) on delete cascade,
  connection_id uuid not null references district_connection(id) on delete restrict,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  contact_name  text not null,
  contact_email text not null,
  notified_at   timestamptz,
  notified_how  text,
  notified_by   uuid references identity.app_user(id),
  notified_note text,
  added_at      timestamptz not null default now(),
  primary key (incident_id, connection_id),
  constraint ck_incident_district_how check (notified_how is null or notified_how in ('email','by_hand')),
  constraint ck_incident_district_told
    check ((notified_at is null) = (notified_how is null)
           and (notified_how is distinct from 'by_hand' or (notified_by is not null and length(btrim(notified_note)) between 5 and 1000)))
);

create table security_incident_notice (
  id             uuid primary key,
  tenant_id      uuid not null references platform.tenant(id) on delete cascade,
  incident_id    uuid not null references security_incident(id) on delete cascade,
  audience       text not null,
  families_scope text,
  organisation_ids uuid[] not null default '{}',
  body           text not null,
  drafted_by     uuid not null references identity.app_user(id),
  drafted_at     timestamptz not null default now(),
  approved_by    uuid references identity.app_user(id),
  approved_at    timestamptz,
  sent_at        timestamptz,
  recipients     int,
  constraint ck_incident_notice_audience check (audience in ('districts','families')),
  constraint ck_incident_notice_scope
    check ((audience = 'families') = (families_scope is not null)
           and (families_scope is null or families_scope in ('district_students','organisations','everyone'))
           and ((families_scope = 'organisations') = (cardinality(organisation_ids) > 0))),
  constraint ck_incident_notice_body check (length(btrim(body)) between 20 and 6000),
  -- Four eyes (D165): whoever wrote it can't approve it.
  constraint ck_incident_notice_four_eyes
    check ((approved_by is null) = (approved_at is null) and approved_by is distinct from drafted_by),
  constraint ck_incident_notice_sent check (sent_at is null or approved_at is not null)
);
-- One draft waiting per audience; approved ones stay as the record.
create unique index ux_incident_notice_draft on security_incident_notice (incident_id, audience) where approved_at is null;

-- Who a families' notice went to: the record that they were told, and what the app lists.
create table security_incident_recipient (
  notice_id     uuid not null references security_incident_notice(id) on delete cascade,
  user_id       uuid not null references identity.app_user(id) on delete cascade,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  notified_at   timestamptz not null default now(),
  emailed_at    timestamptz,
  primary key (notice_id, user_id)
);
create index ix_incident_recipient_user on security_incident_recipient (user_id, notified_at desc);

-- ---------------------------------------------------------------------
-- db/schema/99-rls-and-grants.sql
-- ---------------------------------------------------------------------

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
-- opportunity.listing_search; the assertion at the end of this file enforces it.
grant usage on schema opportunity, public, platform to brighttime_finder;
grant select on opportunity.listing_search to brighttime_finder;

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
--     on opportunity.listing_search.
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
    and not (n.nspname = 'opportunity' and c.relname = 'listing_search' and p.privilege_type = 'SELECT');

  if v_extra is not null then
    raise exception 'brighttime_finder may read only opportunity.listing_search, but also has: %', v_extra;
  end if;
end
$$;

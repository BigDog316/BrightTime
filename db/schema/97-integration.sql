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
create index ix_import_run_source_media_id on import_run (source_media_id) where source_media_id is not null;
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

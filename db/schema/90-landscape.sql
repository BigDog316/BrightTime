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
create index ix_asset_photo_media_id on asset_photo (media_id);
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
create index ix_field_observation_photo_media_id on field_observation (photo_media_id) where photo_media_id is not null;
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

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
create index ix_mentor_profile_avatar_media_id on mentor_profile (avatar_media_id) where avatar_media_id is not null;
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
create index ix_course_unit_media_id on course_unit (media_id) where media_id is not null;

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
create index ix_course_enrollment_certificate_media_id on course_enrollment (certificate_media_id) where certificate_media_id is not null;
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
create index ix_curriculum_resource_media_id on curriculum_resource (media_id) where media_id is not null;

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

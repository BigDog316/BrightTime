-- =====================================================================
-- BrightTime :: migration 0002 :: a note of each enrolment whose attendance was pruned (D178)
--
-- attendance.pruned_enrollment, with the policies and grants db/schema/99-rls-and-grants.sql
-- gives every attendance table: tenant isolation, the actor guard, and the app's and the
-- worker's grants.
-- =====================================================================

-- An enrolment whose attendance was deleted when its retention period was up (D178): only that
-- there was some, and how many rows went. No meetings, times, states or notes. The learner's
-- participation is then kept as it was, rather than recounted from nothing.
create table attendance.pruned_enrollment (
  enrollment_id uuid primary key references enrollment.enrollment(id) on delete cascade,
  tenant_id     uuid not null references platform.tenant(id) on delete cascade,
  pruned_at     timestamptz not null default now(),
  records       int not null,
  constraint ck_pruned_enrollment_records check (records > 0)
);

alter table attendance.pruned_enrollment enable row level security;
alter table attendance.pruned_enrollment force row level security;
create policy tenant_isolation on attendance.pruned_enrollment
  as permissive for all
  to brighttime_app, brighttime_jobs, brighttime_readonly, brighttime_auth
  using (tenant_id = platform.current_tenant_id())
  with check (tenant_id = platform.current_tenant_id());
create policy requires_authenticated_actor on attendance.pruned_enrollment
  as restrictive for all
  to brighttime_app, brighttime_readonly
  using (platform.has_actor())
  with check (platform.has_actor());
grant select, insert, update, delete on attendance.pruned_enrollment to brighttime_app, brighttime_jobs;

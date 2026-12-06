-- =====================================================================
-- BrightTime :: migration 0010 :: one notification email a day (D195)
--
-- notify.email_digest (the choice) and notify.digest_item (what waits for the day's email), with
-- the policies and grants db/schema/99-rls-and-grants.sql gives every notify table that a
-- signed-in person reaches: tenant isolation, the actor guard, and the app's and the worker's
-- grants.
-- =====================================================================

-- One notification email a day instead of one as each comes (D195): a row is the choice.
create table notify.email_digest (
  user_id    uuid primary key references identity.app_user(id) on delete cascade,
  tenant_id  uuid not null references platform.tenant(id) on delete cascade,
  chosen_at  timestamptz not null default now()
);

-- A notification waiting for its person's daily email (D195): what to say and where it leads.
-- Deleted once that email is sent, or can't be.
create table notify.digest_item (
  id          uuid primary key,
  tenant_id   uuid not null references platform.tenant(id) on delete cascade,
  user_id     uuid not null references identity.app_user(id) on delete cascade,
  notification_kind text not null,
  title_key   text not null,
  arguments   jsonb not null default '{}'::jsonb,
  deep_link   text,
  created_at  timestamptz not null default now(),
  expires_at  timestamptz
);
create index ix_digest_item_user on notify.digest_item (user_id, created_at);

alter table notify.email_digest enable row level security;
alter table notify.email_digest force row level security;
create policy tenant_isolation on notify.email_digest
  as permissive for all
  to brighttime_app, brighttime_jobs, brighttime_readonly, brighttime_auth
  using (tenant_id = platform.current_tenant_id())
  with check (tenant_id = platform.current_tenant_id());
create policy requires_authenticated_actor on notify.email_digest
  as restrictive for all
  to brighttime_app, brighttime_readonly
  using (platform.has_actor())
  with check (platform.has_actor());
grant select, insert, update, delete on notify.email_digest to brighttime_app, brighttime_jobs;

alter table notify.digest_item enable row level security;
alter table notify.digest_item force row level security;
create policy tenant_isolation on notify.digest_item
  as permissive for all
  to brighttime_app, brighttime_jobs, brighttime_readonly, brighttime_auth
  using (tenant_id = platform.current_tenant_id())
  with check (tenant_id = platform.current_tenant_id());
create policy requires_authenticated_actor on notify.digest_item
  as restrictive for all
  to brighttime_app, brighttime_readonly
  using (platform.has_actor())
  with check (platform.has_actor());
grant select, insert, update, delete on notify.digest_item to brighttime_app, brighttime_jobs;

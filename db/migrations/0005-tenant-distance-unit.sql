-- =====================================================================
-- BrightTime :: migration 0005 :: miles or kilometres, per tenant (D185)
--
-- platform.tenant.distance_unit: how a search's radius and each result's distance read to
-- families. Miles unless a county's tenant file asks for kilometres, so every tenant already
-- here reads miles. Distances stay in metres everywhere they're kept or sent.
-- =====================================================================

alter table platform.tenant add column distance_unit text not null default 'mi';
alter table platform.tenant add constraint ck_tenant_distance_unit check (distance_unit in ('mi','km'));

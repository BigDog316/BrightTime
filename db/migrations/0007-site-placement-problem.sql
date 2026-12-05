-- =====================================================================
-- BrightTime :: migration 0007 :: why a site wasn't placed (D187)
--
-- directory.site.placement_problem: why the placement job left a site at its neighbourhood's
-- centre, so its organisation can fix the address: not found, found outside the neighbourhood
-- chosen, or found in more than one place in it. Null for every site already here; the next
-- placement of one still waiting sets it.
-- =====================================================================

alter table directory.site add column placement_problem text;
alter table directory.site add constraint ck_site_placement_problem check (placement_problem is null or placement_problem in
  ('not_found','elsewhere','ambiguous'));

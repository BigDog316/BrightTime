-- =====================================================================
-- BrightTime :: migration 0012 :: typo tolerance through the catalogue's words (D197)
--
-- A search whose words match nothing is corrected against a short list of the published
-- catalogue's words, then run as full text, instead of scoring every candidate row of
-- opportunity.listing_search with <<%. The list, opportunity.search_word, is filled here from
-- what is published now; the projector adds to it and the nightly sweep rebuilds it. The finder
-- role may read it, and the assertion in db/schema/99-rls-and-grants.sql allows exactly that.
-- ix_ls_fuzzy served only the old <<% arm, so it goes.
-- =====================================================================

create or replace function opportunity.search_words(p_text text)
returns setof text
language sql immutable strict parallel safe set search_path = pg_catalog as $fn$
  select distinct w
    from regexp_split_to_table(lower(p_text), '[[:space:][:punct:]]+') w
   where char_length(w) between 3 and 60 and w !~ '^[0-9]+$'
$fn$;
grant execute on function opportunity.search_words(text) to brighttime_app, brighttime_jobs;

create table opportunity.search_word (
  tenant_id uuid not null references platform.tenant(id) on delete cascade,
  word      text not null,
  constraint pk_search_word primary key (tenant_id, word)
);
create index ix_search_word_trgm on opportunity.search_word using gist (tenant_id, word gist_trgm_ops);

alter table opportunity.search_word enable row level security;
alter table opportunity.search_word force row level security;
create policy tenant_isolation on opportunity.search_word
  as permissive for all
  to brighttime_app, brighttime_jobs, brighttime_readonly, brighttime_auth
  using (tenant_id = platform.current_tenant_id())
  with check (tenant_id = platform.current_tenant_id());
grant select, insert, update, delete on opportunity.search_word to brighttime_app, brighttime_jobs;
grant select on opportunity.search_word to brighttime_finder;

insert into opportunity.search_word (tenant_id, word)
select distinct ls.tenant_id, w
  from opportunity.listing_search ls
 cross join lateral opportunity.search_words(ls.fuzzy_text) w
 where ls.is_published
on conflict do nothing;

drop index opportunity.ix_ls_fuzzy;

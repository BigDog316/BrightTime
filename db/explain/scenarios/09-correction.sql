-- The correction a misspelt search runs first (D197): each word the catalogue doesn't have,
-- replaced by its nearest word that it does, at the threshold the finder pins (SET LOCAL there).
-- Expected: the word list read by its primary key and by ix_search_word_trgm in distance order
-- (a nearest-neighbour scan, stopped by the LIMIT at its first row); never listing_search, and
-- no JIT (the words are an array's, estimated as a handful, not a thousand).
set pg_trgm.strict_word_similarity_threshold = 0.5;
explain (analyze, buffers, verbose, settings)
select string_agg(c.word, ' ' order by q.n) as corrected, coalesce(bool_or(c.word <> q.w), false) as changed
from unnest(regexp_split_to_array(lower('baskitball'), '[[:space:][:punct:]]+')) with ordinality as q(w, n)
cross join lateral (
  select coalesce(
    (select s.word from opportunity.search_word s
      where s.tenant_id = current_setting('brighttime.tenant_id')::uuid and s.word = q.w),
    (select near.word from (
       select s.word from opportunity.search_word s
        where s.tenant_id = current_setting('brighttime.tenant_id')::uuid
        order by s.word <->>> q.w, s.word
        limit 1) near
      where q.w <<% near.word),
    q.w) as word
  offset 0
) c
where q.w <> '';

-- Typo tolerance (D197). "baskitball" matches nothing by its words, in the county's language or
-- any other, so the finder corrects it against the catalogue's words (09-correction) and searches
-- "basketball" as every catalogue language reads it: one tsquery of the three configurations'.
-- Expected: what 02 expects, Bitmap Index Scan on ix_ls_fts, then rank + sort.
explain (analyze, buffers, verbose, settings)
select ls.listing_id, ts_rank_cd(ls.search_vector, q.query, 32) as rank
from opportunity.listing_search ls,
     (select websearch_to_tsquery('platform.ts_en', 'basketball')
          || websearch_to_tsquery('platform.ts_es', 'basketball')
          || websearch_to_tsquery('platform.ts_simple', 'basketball')) as q(query)
where ls.tenant_id = current_setting('brighttime.tenant_id')::uuid
  and ls.is_published
  and ls.search_vector @@ q.query
order by rank desc, ls.listing_id
limit 24;

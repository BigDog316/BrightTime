using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Opportunities.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Opportunities.Retention;

/// <summary>
/// Rebuilds the county's word list (<c>opportunity.search_word</c>, D197) from its published
/// search rows each night: words no published listing has any more are dropped, and any missing
/// are added. The projector only ever adds, so a listing unpublished or reworded leaves its old
/// words until tonight; one of them can only ever correct a search to words that find nothing.
/// </summary>
public sealed class SearchWordUpkeep(OpportunitiesDbContext db) : ITenantUpkeep
{
    public string Name => "search_word";

    /// <summary>Drops words no published listing has, then adds any missing, in one transaction; returns how many were dropped.</summary>
    public Task<long> RunAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            int gone = await db.Database.ExecuteSqlAsync(
                $"""
                 delete from opportunity.search_word s
                  where not exists (
                    select 1 from opportunity.listing_search ls
                     cross join lateral opportunity.search_words(ls.fuzzy_text) w
                     where ls.is_published and w = s.word)
                 """, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into opportunity.search_word (tenant_id, word)
                 select distinct platform.current_tenant_id(), w
                   from opportunity.listing_search ls
                  cross join lateral opportunity.search_words(ls.fuzzy_text) w
                  where ls.is_published
                 on conflict do nothing
                 """, ct).ConfigureAwait(false);
            return (long)gone;
        }, cancellationToken);
}

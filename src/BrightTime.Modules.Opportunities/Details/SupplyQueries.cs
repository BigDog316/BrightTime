using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Opportunities.Details;

/// <summary>Running programs by neighbourhood (D141), under the tenant's row-level security.</summary>
public sealed class SupplyQueries(OpportunitiesDbContext db) : ISupplyQueries
{
    public Task<IReadOnlyList<SupplyProgram>> RunningAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<SupplyProgram>>(async ct =>
            await db.Database.SqlQuery<SupplyProgram>(
                    $"""
                     with running as (
                       select l.id, l.age_min, l.age_max, l.capacity_total, l.is_free, l.cost_model, l.cost_cents_min
                         from opportunity.listing l
                        where l.status = 'published' and l.kind = 'program' and l.modality in ('in_person', 'hybrid')
                          and (l.publish_at is null or l.publish_at <= {from}) and (l.expires_at is null or l.expires_at > {from})
                          and exists (select 1 from opportunity.listing_occurrence o
                                       where o.listing_id = l.id and not o.is_cancelled
                                         and o.starts_at >= {from} and o.starts_at < {to})
                     ),
                     sites as (
                       select ls.listing_id, s.neighbourhood_id,
                              count(*) over (partition by ls.listing_id) as site_count
                         from opportunity.listing_site ls
                         join directory.site s on s.id = ls.site_id and s.is_active
                        where ls.listing_id in (select id from running)
                     ),
                     category as (
                       select distinct on (lt.listing_id) lt.listing_id,
                              case when p.vocabulary = 'category' then p.id else t.id end as category_id
                         from opportunity.listing_term lt
                         join platform.taxonomy_term t on t.id = lt.term_id and t.vocabulary = 'category'
                         left join platform.taxonomy_term p on p.id = t.parent_id
                        where lt.listing_id in (select id from running)
                        order by lt.listing_id, lt.is_primary desc, t.sort_order, t.code
                     )
                     select r.id as "ListingId", s.neighbourhood_id as "NeighbourhoodId",
                            r.age_min::int as "AgeMin", r.age_max::int as "AgeMax",
                            case when r.capacity_total is null then null
                                 else sum(r.capacity_total::numeric / s.site_count) end as "Seats",
                            (r.is_free or r.cost_model = 'stipend_paid') as "IsFree",
                            case when r.is_free or r.cost_model = 'stipend_paid' then 0 else r.cost_cents_min end as "LowestCostCents",
                            c.category_id as "CategoryId"
                       from running r
                       join sites s on s.listing_id = r.id
                       left join category c on c.listing_id = r.id
                      where s.neighbourhood_id is not null
                      group by r.id, s.neighbourhood_id, r.age_min, r.age_max, r.capacity_total, r.is_free, r.cost_model, r.cost_cents_min, c.category_id
                      order by r.id, s.neighbourhood_id
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);
}

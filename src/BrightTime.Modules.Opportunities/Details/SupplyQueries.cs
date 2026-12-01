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
                       select ls.listing_id, s.id as site_id, s.neighbourhood_id,
                              st_x(s.location::geometry) as longitude, st_y(s.location::geometry) as latitude,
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
                     select r.id as "ListingId", s.site_id as "SiteId", s.neighbourhood_id as "NeighbourhoodId",
                            s.longitude as "Longitude", s.latitude as "Latitude",
                            r.age_min::int as "AgeMin", r.age_max::int as "AgeMax",
                            r.capacity_total::numeric / s.site_count as "Seats",
                            (r.is_free or r.cost_model = 'stipend_paid') as "IsFree",
                            case when r.is_free or r.cost_model = 'stipend_paid' then 0 else r.cost_cents_min end as "LowestCostCents",
                            c.category_id as "CategoryId"
                       from running r
                       join sites s on s.listing_id = r.id
                       left join category c on c.listing_id = r.id
                      order by r.id, s.site_id
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    public Task<IReadOnlyList<ListingFacts>> ListingFactsAsync(IReadOnlyCollection<Guid> listingIds, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(listingIds);
        Guid[] ids = [.. listingIds.Distinct()];
        return db.InTransactionAsync<IReadOnlyList<ListingFacts>>(async ct =>
            await db.Database.SqlQuery<ListingFacts>(
                    $"""
                     select l.id as "ListingId", l.org_id as "OrgId",
                            (select s.neighbourhood_id from opportunity.listing_site ls join directory.site s on s.id = ls.site_id
                              where ls.listing_id = l.id and s.is_active and s.neighbourhood_id is not null order by s.id limit 1) as "NeighbourhoodId",
                            (select case when p.vocabulary = 'category' then p.id else t.id end
                               from opportunity.listing_term lt
                               join platform.taxonomy_term t on t.id = lt.term_id and t.vocabulary = 'category'
                               left join platform.taxonomy_term p on p.id = t.parent_id
                              where lt.listing_id = l.id
                              order by lt.is_primary desc, t.sort_order, t.code limit 1) as "CategoryId",
                            l.modality as "Modality",
                            (l.status = 'published' and (l.publish_at is null or l.publish_at <= {at}) and (l.expires_at is null or l.expires_at > {at})) as "Live",
                            l.title as "Title"
                       from opportunity.listing l
                      where l.id = any({ids})
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);
    }
}

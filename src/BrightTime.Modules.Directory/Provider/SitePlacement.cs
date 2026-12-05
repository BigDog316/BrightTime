using BrightTime.Abstractions.Geocoding;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Outbox;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Contracts.Messages;
using BrightTime.Modules.Directory.Domain;
using BrightTime.Modules.Directory.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Geo;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Modules.Directory.Provider;

/// <summary>What placing a site came to.</summary>
public enum SitePlaced
{
    /// <summary>Moved to its address, close enough to measure distance from.</summary>
    Placed,

    /// <summary>Nothing to do: no street address, already placed, gone, or no geocoder set up.</summary>
    Skipped,

    /// <summary>The address wasn't found in the county, or only as a town or a postcode.</summary>
    NotFound,

    /// <summary>Found, but outside the neighbourhood the organisation chose, so one of the two is wrong.</summary>
    Elsewhere,

    /// <summary>Found in more than one place in the neighbourhood chosen (D187): which one isn't guessed.</summary>
    Ambiguous,
}

public sealed record SitePlacementPayload(Guid SiteId);

/// <summary>
/// Finds a site's address (Q7, D183): the job booked when a site is made or its address changes,
/// so a slow or absent geocoder never holds up the organisation's form.
/// </summary>
/// <remarks>
/// <para>
/// Until it's found, a site stays at its neighbourhood's centre with <c>locality</c> accuracy,
/// which distance search skips. A street or better moves it there, and publishes
/// <see cref="SiteChanged"/> so its listings are re-projected with the new place.
/// </para>
/// <para>
/// A match must land in the neighbourhood the organisation chose: if none does, the address or
/// the neighbourhood is wrong, and the centre of the one they chose is the safer guess. Of the
/// geocoder's different places (D187), the one in that neighbourhood is taken; if two are, neither
/// is. Whichever of these it comes to is kept as the site's <c>placement_problem</c>, which its
/// organisation sees beside the site, until it's placed or its address changes. A geocoder
/// that can't answer fails the job, which the runner retries; one that isn't set up leaves the
/// site where it is, and <see cref="SitePlacementScheduler"/> books every waiting site again when
/// the worker next starts.
/// </para>
/// </remarks>
public sealed partial class SitePlacement(
    DirectoryDbContext db, ITenantContext tenant, IClock clock, IGeocoder geocoder, IGeographyQueries geography,
    IAuditWriter audit, ILogger<SitePlacement> logger) : IJobHandler
{
    public static string JobType => "directory.place_site";

    public const string PlacedAction = "site.placed";

    /// <summary>One placement per site waits at a time.</summary>
    public static string KeyFor(Guid site) => $"{JobType}:{site:N}";

    /// <summary>Has a street address and is still at its neighbourhood's centre.</summary>
    public static bool NeedsPlacing(Site site)
    {
        ArgumentNullException.ThrowIfNull(site);
        return !string.IsNullOrWhiteSpace(site.AddressLine1) && site.GeocodeAccuracy == GeocodeAccuracyValues.Locality;
    }

    /// <summary>Books the site's placement in the caller's transaction, when it needs one.</summary>
    internal static async Task BookIfNeededAsync(DirectoryDbContext db, Site site, CancellationToken ct)
    {
        if (NeedsPlacing(site))
        {
            await db.EnqueueJobAsync(Request(new TenantId(site.TenantId), site.Id), ct).ConfigureAwait(false);
        }
    }

    internal static JobRequest Request(TenantId tenant, Guid site) => new()
    {
        JobType = JobType,
        TenantId = tenant,
        UniqueKey = KeyFor(site),
        Payload = new SitePlacementPayload(site),
    };

    /// <summary>The line sent to the geocoder: street, town, state and ZIP. Never the second line, which is a suite or a room.</summary>
    public static string QueryFor(Site site)
    {
        ArgumentNullException.ThrowIfNull(site);
        string stateZip = string.Join(' ', new[] { site.RegionCode ?? "NY", site.PostalCode }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        return string.Join(", ", new[] { site.AddressLine1, site.Locality, stateZip }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
    }

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await PlaceAsync(context.ReadPayload<SitePlacementPayload>().SiteId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SitePlaced> PlaceAsync(Guid siteId, CancellationToken cancellationToken = default)
    {
        if (!geocoder.IsConfigured)
        {
            return SitePlaced.Skipped;
        }

        Site? before = await db.InTransactionAsync(ct => db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, ct), cancellationToken)
            .ConfigureAwait(false);
        if (before is null || !NeedsPlacing(before))
        {
            return SitePlaced.Skipped;
        }

        // Outside any transaction: nothing is held open while the geocoder thinks.
        GeoBox? county = await geography.GetExtentAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<GeocodeResult> places = GeocodePlaces.Distinct(
            await geocoder.GeocodeCacheableAsync(QueryFor(before), county, cancellationToken).ConfigureAwait(false));
        if (places.Count == 0)
        {
            LogNotFound(logger, siteId);
            return await NoteAsync(siteId, before, SitePlaced.NotFound, PlacementProblems.NotFound, cancellationToken).ConfigureAwait(false);
        }

        List<GeocodeResult> inHood = [];
        foreach (GeocodeResult place in places)
        {
            Guid? hood = await geography.GetNeighbourhoodAtAsync(place.Coordinate.Longitude, place.Coordinate.Latitude, cancellationToken)
                .ConfigureAwait(false);
            if (hood is not null && hood == before.NeighbourhoodId)
            {
                inHood.Add(place);
            }
        }

        if (inHood.Count == 0)
        {
            LogElsewhere(logger, siteId);
            return await NoteAsync(siteId, before, SitePlaced.Elsewhere, PlacementProblems.Elsewhere, cancellationToken).ConfigureAwait(false);
        }

        if (inHood.Count > 1)
        {
            LogAmbiguous(logger, siteId, inHood.Count);
            return await NoteAsync(siteId, before, SitePlaced.Ambiguous, PlacementProblems.Ambiguous, cancellationToken).ConfigureAwait(false);
        }

        GeocodeResult found = inHood[0];
        string accuracy = ValueOf(found.Accuracy);
        return await db.InTransactionAsync(async ct =>
        {
            Site? site = await db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ct).ConfigureAwait(false);

            // Edited while the geocoder looked: that edit booked its own placement.
            if (site is null || !NeedsPlacing(site) || SiteEditor.AddressKey(site) != SiteEditor.AddressKey(before))
            {
                return SitePlaced.Skipped;
            }

            site.Location = OrganisationApplications.PointAt(found.Coordinate);
            site.GeocodeAccuracy = accuracy;
            site.PlacementProblem = null;
            site.UpdatedAt = clock.UtcNow;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await db.PublishAsync(tenant.TenantId,
                new SiteChanged(new OrganisationId(site.OrgId), site.Id, site.NeighbourhoodId, site.IsActive, clock.UtcNow), ct).ConfigureAwait(false);
            await audit.RecordInTransactionAsync(db, new AuditAccess
            {
                Action = PlacedAction,
                ActorOrgId = new OrganisationId(site.OrgId),
                SubjectKind = "site",
                SubjectIds = [site.Id],
                Detail = new Dictionary<string, string> { ["accuracy"] = accuracy },
            }, ct).ConfigureAwait(false);
            return SitePlaced.Placed;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps why the site wasn't placed, for its organisation to see, unless it was edited while
    /// the geocoder looked: that edit booked its own placement.
    /// </summary>
    private Task<SitePlaced> NoteAsync(Guid siteId, Site before, SitePlaced outcome, string problem, CancellationToken cancellationToken) =>
        db.InTransactionAsync(async ct =>
        {
            Site? site = await db.Sites.FirstOrDefaultAsync(s => s.Id == siteId, ct).ConfigureAwait(false);
            if (site is null || !NeedsPlacing(site) || SiteEditor.AddressKey(site) != SiteEditor.AddressKey(before))
            {
                return SitePlaced.Skipped;
            }

            if (site.PlacementProblem != problem)
            {
                site.PlacementProblem = problem;
                site.UpdatedAt = clock.UtcNow;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            return outcome;
        }, cancellationToken);

    /// <summary>The column's word for an accuracy good enough to place a site.</summary>
    public static string ValueOf(GeocodeAccuracy accuracy) => accuracy switch
    {
        GeocodeAccuracy.Rooftop => GeocodeAccuracyValues.Rooftop,
        GeocodeAccuracy.Parcel => GeocodeAccuracyValues.Parcel,
        GeocodeAccuracy.Interpolated => GeocodeAccuracyValues.Interpolated,
        GeocodeAccuracy.Street => GeocodeAccuracyValues.Street,
        _ => throw new ArgumentOutOfRangeException(nameof(accuracy), accuracy, "Too coarse to place a site."),
    };

    [LoggerMessage(EventId = 4351, Level = LogLevel.Information,
        Message = "Site {Site}'s address wasn't found closely enough in the county; it stays at its neighbourhood's centre.")]
    private static partial void LogNotFound(ILogger logger, Guid site);

    [LoggerMessage(EventId = 4352, Level = LogLevel.Warning,
        Message = "Site {Site}'s address was found outside the neighbourhood its organisation chose; it stays at that neighbourhood's centre.")]
    private static partial void LogElsewhere(ILogger logger, Guid site);

    [LoggerMessage(EventId = 4354, Level = LogLevel.Warning,
        Message = "Site {Site}'s address was found in {Places} places in the neighbourhood its organisation chose; it stays at that neighbourhood's centre.")]
    private static partial void LogAmbiguous(ILogger logger, Guid site, int places);
}

/// <summary>
/// When the worker starts with a geocoder, books a placement for every site still waiting for
/// one (D183): those made before there was a geocoder, and those whose jobs ran out of retries.
/// </summary>
public sealed partial class SitePlacementScheduler(
    IServiceScopeFactory scopes, NpgsqlDataSource dataSource, IGeocoder geocoder, ILogger<SitePlacementScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!geocoder.IsConfigured)
        {
            return;
        }

        foreach (Guid tenant in await TenantsAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                await BookAsync(scope.ServiceProvider, new TenantId(tenant), stoppingToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One tenant's failure must not stop the others'; the next start tries again.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogFailed(logger, tenant, ex.GetType().Name);
            }
        }
    }

    /// <summary>Books a placement for each of the tenant's sites that needs one; returns how many were booked.</summary>
    public static Task<int> BookAsync(IServiceProvider services, TenantId tenant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetRequiredService<TenantContext>().SetTenant(tenant, TimeZoneInfo.Utc, Locale.Default);
        DirectoryDbContext db = services.GetRequiredService<DirectoryDbContext>();
        return db.InTransactionAsync(async ct =>
        {
            List<Guid> waiting = await db.Sites.AsNoTracking()
                .Where(s => s.GeocodeAccuracy == GeocodeAccuracyValues.Locality && s.AddressLine1 != null && s.AddressLine1.Trim() != "")
                .Select(s => s.Id)
                .ToListAsync(ct).ConfigureAwait(false);
            int booked = 0;
            foreach (Guid site in waiting)
            {
                booked += await db.EnqueueJobAsync(SitePlacement.Request(tenant, site), ct).ConfigureAwait(false) ? 1 : 0;
            }

            return booked;
        }, cancellationToken);
    }

    private async Task<List<Guid>> TenantsAsync(CancellationToken ct)
    {
        // As the retention sweep's: the jobs login sees every tenant's domains without a tenant set.
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using NpgsqlCommand command = new("select distinct tenant_id from platform.tenant_domain", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        List<Guid> tenants = [];
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            tenants.Add(reader.GetGuid(0));
        }

        return tenants;
    }

    [LoggerMessage(EventId = 4353, Level = LogLevel.Error, Message = "Booking site placements failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

public static class SitePlacementJobs
{
    /// <summary>The placement job and the catch-up at the worker's start. The host adds a geocoder with <c>AddGeocoding</c>.</summary>
    public static IServiceCollection AddSitePlacementJobs(this IServiceCollection services)
    {
        services.AddJobHandler<SitePlacement>();
        services.AddHostedService<SitePlacementScheduler>();
        return services;
    }
}

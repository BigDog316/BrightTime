using System.Globalization;
using BrightTime.Abstractions.Geocoding;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Directory.Persistence;
using BrightTime.Modules.Directory.Provider;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Modules.Platform.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using BrightTime.TestDoubles;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Api.Tests;

/// <summary>
/// Placing a site at its address (Q7, D183): the job the site form books, run as the worker runs
/// it, with a geocoder that knows only what the test tells it.
/// </summary>
[Collection(ApiDatabase.Name)]
public sealed class SitePlacementTests(ApiFixture api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void RequireDatabase() =>
        Assert.SkipUnless(api.IsAvailable, "Set BRIGHTTIME_TEST_CONNECTION to a PostgreSQL 18 + PostGIS superuser connection.");

    /// <summary>Two seeded sites, each inside the neighbourhood it names, in different neighbourhoods.</summary>
    private async Task<(Spot Here, Spot There)> SpotsAsync()
    {
        string found = await api.ScalarAsync<string>(
            """
            select string_agg(x, ';') from (
              select distinct on (s.neighbourhood_id)
                     s.org_id || ' ' || s.neighbourhood_id || ' ' || st_y(s.location::geometry) || ' ' || st_x(s.location::geometry) as x
                from directory.site s join platform.neighbourhood n on n.id = s.neighbourhood_id
               where s.tenant_id = @t and n.kind = 'neighbourhood' and st_covers(n.boundary, s.location)
               order by s.neighbourhood_id, s.id
               limit 2) two
            """, ("t", api.Data.TenantId));
        Spot[] spots = [.. found.Split(';').Select(Spot.Parse)];
        spots.Length.ShouldBe(2);
        return (spots[0], spots[1]);
    }

    private sealed record Spot(Guid Org, Guid Hood, double Lat, double Lon)
    {
        public static Spot Parse(string text)
        {
            string[] p = text.Split(' ');
            return new Spot(Guid.Parse(p[0]), Guid.Parse(p[1]), double.Parse(p[2], CultureInfo.InvariantCulture), double.Parse(p[3], CultureInfo.InvariantCulture));
        }
    }

    /// <summary>A site as the form leaves it: at its neighbourhood's centre, waiting to be found.</summary>
    private async Task<(Guid Id, string Query)> WaitingSiteAsync(Spot spot, string? street = null)
    {
        Guid id = Guid.CreateVersion7();
        street ??= $"{System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, 999)} Placement Way";
        await api.ExecuteAsync(
            """
            insert into directory.site (id, tenant_id, org_id, name, address_line1, address_line2, locality, region_code, postal_code,
                                        location, geocode_accuracy, neighbourhood_id)
            select @id, @t, @o, 'Placement ' || left(@id::text, 8), @street, 'Room 4', 'Fenwick Hollow', 'NY', '10598',
                   n.centroid, 'locality', n.id
              from platform.neighbourhood n where n.id = @h
            """, ("id", id), ("t", api.Data.TenantId), ("o", spot.Org), ("street", street), ("h", spot.Hood));
        return (id, $"{street}, Fenwick Hollow, NY 10598");
    }

    private async Task<string> SiteAsync(Guid site) =>
        await api.ScalarAsync<string>(
            "select geocode_accuracy || ' ' || round(st_y(location::geometry)::numeric, 5) || ' ' || round(st_x(location::geometry)::numeric, 5) from directory.site where id = @s",
            ("s", site));

    private async Task<string> ProblemAsync(Guid site) =>
        await api.ScalarAsync<string>("select coalesce(placement_problem, 'none') from directory.site where id = @s", ("s", site));

    private static string At(string accuracy, double lat, double lon) =>
        string.Create(CultureInfo.InvariantCulture, $"{accuracy} {Math.Round(lat, 5):0.00000} {Math.Round(lon, 5):0.00000}");

    private async Task<T> AsWorkerAsync<T>(IGeocoder geocoder, Func<IServiceProvider, Task<T>> work)
    {
        string jobs = api.JobsConnection;
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IClock>(SystemClock.Instance);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddBrightTimeDbContext<DirectoryDbContext>(jobs, DirectoryDbContext.SchemaName, DirectoryDbContext.MigrationsHistoryTable);
        services.AddBrightTimeDbContext<PlatformDbContext>(jobs, PlatformDbContext.SchemaName, PlatformDbContext.MigrationsHistoryTable);
        services.AddScoped<IGeographyQueries, PlatformQueries>();
        services.AddScoped(sp => new AuditTrail(sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>()));
        services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditTrail>());
        services.AddSingleton(geocoder);
        services.AddScoped<SitePlacement>();

        await using ServiceProvider worker = services.BuildServiceProvider();
        await using AsyncServiceScope scope = worker.CreateAsyncScope();
        TenantContext context = scope.ServiceProvider.GetRequiredService<TenantContext>();
        context.SetTenant(new TenantId(api.Data.TenantId), TimeZoneInfo.Utc, Locale.English);
        context.SetActor(UserId.None, ActorKind.Job);
        return await work(scope.ServiceProvider);
    }

    private Task<SitePlaced> PlaceAsync(IGeocoder geocoder, Guid site) =>
        AsWorkerAsync(geocoder, sp => sp.GetRequiredService<SitePlacement>().PlaceAsync(site, Ct));

    [Fact]
    public async Task A_site_found_in_its_neighbourhood_moves_to_its_address_and_its_listings_are_told()
    {
        RequireDatabase();
        (Spot here, _) = await SpotsAsync();
        (Guid site, string query) = await WaitingSiteAsync(here);
        FakeGeocoder geocoder = new();
        geocoder.Answer(query, here.Lat, here.Lon, GeocodeAccuracy.Rooftop);

        (await PlaceAsync(geocoder, site)).ShouldBe(SitePlaced.Placed);

        (await SiteAsync(site)).ShouldBe(At("rooftop", here.Lat, here.Lon));
        geocoder.LastWithin.ShouldNotBeNull().Contains(new SharedKernel.Geo.Coordinate(here.Lat, here.Lon)).ShouldBeTrue();
        (await api.ScalarAsync<long>(
            "select count(*) from platform.outbox_message where message_type = 'directory.site.changed' and payload->>'siteId' = @s",
            ("s", site.ToString()))).ShouldBe(1);
        (await api.ScalarAsync<string>(
            "select detail->>'accuracy' from platform.audit_event where action = @a and @s = any(subject_ids)",
            ("a", SitePlacement.PlacedAction), ("s", site))).ShouldBe("rooftop");

        // Placed now, so a second run has nothing to do.
        (await PlaceAsync(geocoder, site)).ShouldBe(SitePlaced.Skipped);
    }

    [Fact]
    public async Task A_site_found_in_another_neighbourhood_or_only_as_a_town_or_not_at_all_stays_at_its_centre()
    {
        RequireDatabase();
        (Spot here, Spot there) = await SpotsAsync();
        FakeGeocoder geocoder = new();

        (Guid elsewhere, string elsewhereQuery) = await WaitingSiteAsync(here);
        geocoder.Answer(elsewhereQuery, there.Lat, there.Lon);
        (Guid town, string townQuery) = await WaitingSiteAsync(here);
        geocoder.Answer(townQuery, here.Lat, here.Lon, GeocodeAccuracy.Locality);
        (Guid unknown, _) = await WaitingSiteAsync(here);

        (await PlaceAsync(geocoder, elsewhere)).ShouldBe(SitePlaced.Elsewhere);
        (await PlaceAsync(geocoder, town)).ShouldBe(SitePlaced.NotFound);
        (await PlaceAsync(geocoder, unknown)).ShouldBe(SitePlaced.NotFound);

        foreach ((Guid site, string problem) in new[] { (elsewhere, "elsewhere"), (town, "not_found"), (unknown, "not_found") })
        {
            (await SiteAsync(site)).ShouldStartWith("locality ");
            (await ProblemAsync(site)).ShouldBe(problem, "kept for its organisation to see (D187)");
            (await api.ScalarAsync<bool>(
                "select st_dwithin(s.location, n.centroid, 1) from directory.site s join platform.neighbourhood n on n.id = s.neighbourhood_id where s.id = @s",
                ("s", site))).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task Of_several_places_the_one_in_its_neighbourhood_is_taken_and_two_in_it_are_left_for_the_organisation()
    {
        RequireDatabase();
        (Spot here, Spot there) = await SpotsAsync();
        FakeGeocoder geocoder = new();

        // The best match is in another neighbourhood; the second is in the site's own.
        (Guid second, string secondQuery) = await WaitingSiteAsync(here);
        geocoder.AnswerPlaces(secondQuery, ("Placement Way, Eastfield", there.Lat, there.Lon), ("Placement Way, Fenwick Hollow", here.Lat, here.Lon));
        (await PlaceAsync(geocoder, second)).ShouldBe(SitePlaced.Placed);
        (await SiteAsync(second)).ShouldBe(At("parcel", here.Lat, here.Lon));
        (await ProblemAsync(second)).ShouldBe("none");

        // Two places in its own neighbourhood, more than a kilometre apart: neither is guessed.
        string pair = await api.ScalarAsync<string>(
            """
            with h as (
              select id, boundary::geometry as g from platform.neighbourhood
               where tenant_id = @t and kind = 'neighbourhood' order by st_area(boundary) desc limit 1),
            p as (select h.id, (st_dump(st_generatepoints(h.g, 40, 7))).geom as pt from h)
            select a.id || ' ' || st_y(a.pt) || ' ' || st_x(a.pt) || ' ' || st_y(b.pt) || ' ' || st_x(b.pt)
              from p a cross join p b
             order by st_distance(a.pt::geography, b.pt::geography) desc limit 1
            """, ("t", api.Data.TenantId));
        string[] parts = pair.Split(' ');
        double[] at = [.. parts[1..].Select(v => double.Parse(v, CultureInfo.InvariantCulture))];
        new SharedKernel.Geo.Coordinate(at[0], at[1]).MetresTo(new SharedKernel.Geo.Coordinate(at[2], at[3])).ShouldBeGreaterThan(GeocodePlaces.SamePlaceMetres);
        Spot big = here with { Hood = Guid.Parse(parts[0]) };
        (Guid twice, string twiceQuery) = await WaitingSiteAsync(big);
        geocoder.AnswerPlaces(twiceQuery, ("Placement Way, North", at[0], at[1]), ("Placement Way, South", at[2], at[3]));

        (await PlaceAsync(geocoder, twice)).ShouldBe(SitePlaced.Ambiguous);
        (await SiteAsync(twice)).ShouldStartWith("locality ");
        (await ProblemAsync(twice)).ShouldBe("ambiguous");

        // Found in its neighbourhood once the address is put right: placed, and the reason goes.
        geocoder.AnswerPlaces(twiceQuery, ("Placement Way, North", at[0], at[1]));
        (await PlaceAsync(geocoder, twice)).ShouldBe(SitePlaced.Placed);
        (await ProblemAsync(twice)).ShouldBe("none");
    }

    [Fact]
    public async Task A_geocoder_that_cant_answer_fails_the_job_for_a_retry_and_none_set_up_leaves_it_be()
    {
        RequireDatabase();
        (Spot here, _) = await SpotsAsync();
        (Guid site, string query) = await WaitingSiteAsync(here);
        FakeGeocoder down = new() { Down = true };
        down.Answer(query, here.Lat, here.Lon);

        await Should.ThrowAsync<GeocoderUnavailableException>(() => PlaceAsync(down, site));
        (await PlaceAsync(NoGeocoder.Instance, site)).ShouldBe(SitePlaced.Skipped);
        (await SiteAsync(site)).ShouldStartWith("locality ");
    }

    [Fact]
    public async Task The_worker_books_every_site_still_waiting_and_none_already_placed()
    {
        RequireDatabase();
        (Spot here, _) = await SpotsAsync();
        (Guid waiting, _) = await WaitingSiteAsync(here);
        (Guid blank, _) = await WaitingSiteAsync(here, street: "  ");
        Guid seeded = api.Data.Sites[0].Id;

        await AsWorkerAsync(NoGeocoder.Instance, sp => SitePlacementScheduler.BookAsync(sp, new TenantId(api.Data.TenantId), Ct));

        async Task<long> BookedAsync(Guid site) => await api.ScalarAsync<long>(
            "select count(*) from platform.job where unique_key = @k and state = 'ready'", ("k", SitePlacement.KeyFor(site)));
        (await BookedAsync(waiting)).ShouldBe(1);
        (await BookedAsync(blank)).ShouldBe(0, "no street, nothing to look up");
        (await BookedAsync(seeded)).ShouldBe(0, "seeded sites have their places");

        // Booking again collapses into the job already waiting.
        await AsWorkerAsync(NoGeocoder.Instance, sp => SitePlacementScheduler.BookAsync(sp, new TenantId(api.Data.TenantId), Ct));
        (await BookedAsync(waiting)).ShouldBe(1);
    }

    [Fact]
    public void The_geocoder_is_asked_for_the_street_town_state_and_zip_and_never_the_second_line()
    {
        SitePlacement.QueryFor(new Modules.Directory.Domain.Site
        {
            Name = "Annex",
            AddressLine1 = " 12 Mill Street ",
            AddressLine2 = "Room 4",
            Locality = "Fenwick Hollow",
            RegionCode = "NY",
            PostalCode = "10598",
        }).ShouldBe("12 Mill Street, Fenwick Hollow, NY 10598");
    }
}

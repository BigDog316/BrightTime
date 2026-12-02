using System.Collections.Concurrent;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.Modules.Opportunities.Persistence;
using BrightTime.Modules.Opportunities.Search;
using BrightTime.SharedKernel.Geo;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Paging;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// The tenancy plumbing as the application uses it: a module context, registered with
/// its interceptors, connecting as a login role that is subject to row-level security.
/// Until now the interceptor had only been read, never run against a database.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class EfTenancyTests(DatabaseFixture database)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string AppLogin = "bt_app_login";
    private const string AppPassword = "bt-test-only";

    [Fact]
    public async Task A_listing_saved_through_ef_is_visible_to_its_tenant_only()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");

        (Guid tenantA, Guid orgA) = await SeedTenantAndOrgAsync("efa");
        (Guid tenantB, _) = await SeedTenantAndOrgAsync("efb");
        Guid listing = UuidV7.NewId();

        await using (AsyncServiceScope scope = Scope(tenantA))
        {
            OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();
            db.Listings.Add(NewListing(listing, tenantA, orgA));
            await db.SaveChangesAsync(Ct);
        }

        int seenByA = await CountListingAsync(tenantA, listing);
        int seenByB = await CountListingAsync(tenantB, listing);

        seenByA.ShouldBe(1);
        seenByB.ShouldBe(0, "row-level security must hide another tenant's listing from EF too");
    }

    [Fact]
    public async Task A_single_row_save_still_runs_with_the_tenant_set()
    {
        // EF Core skips the transaction for a one-statement save unless told otherwise. If it
        // did here, the tenant would never be set and the policy's WITH CHECK would refuse the
        // insert. AutoTransactionBehavior.Always is what makes this pass.
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");

        (Guid tenant, Guid org) = await SeedTenantAndOrgAsync("single");

        await using AsyncServiceScope scope = Scope(tenant);
        OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();
        db.Listings.Add(NewListing(UuidV7.NewId(), tenant, org));

        int written = await db.SaveChangesAsync(Ct);

        written.ShouldBe(1);
    }

    [Fact]
    public async Task A_read_outside_a_transaction_fails_loudly_instead_of_returning_nothing()
    {
        // Without a transaction there is no tenant, and RLS would quietly return zero rows.
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");

        (Guid tenant, _) = await SeedTenantAndOrgAsync("loud");

        await using AsyncServiceScope scope = Scope(tenant);
        OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();

        InvalidOperationException error = await Should.ThrowAsync<InvalidOperationException>(
            () => db.Listings.CountAsync(Ct));

        error.Message.ShouldContain("outside a transaction");
    }

    [Fact]
    public async Task A_tenant_does_not_outlive_its_transaction_on_a_pooled_connection()
    {
        // set_config(..., is_local => true) unwinds at commit. A connection returned to the
        // pool must not carry one request's tenant into the next.
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");

        (Guid tenant, _) = await SeedTenantAndOrgAsync("pool");

        // A pool of one, so the host's next connection is the very one EF just used (D156).
        string connection = PoolOfOne("bt-pool-reuse");
        int efBackend = 0;
        await using (AsyncServiceScope scope = Scope(tenant, connection))
        {
            OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();
            await db.InTransactionAsync(async ct =>
            {
                efBackend = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
                return await db.Listings.CountAsync(ct);
            }, Ct);
        }

        NpgsqlDataSource host = Provider(connection).GetRequiredService<NpgsqlDataSource>();
        await using NpgsqlConnection reused = await host.OpenConnectionAsync(Ct);
        string? leftOver = await Sql.ScalarAsync<string>(reused, null,
            "select coalesce(current_setting('brighttime.tenant_id', true), '')", []);

        reused.ProcessID.ShouldBe(efBackend);
        leftOver.ShouldBeEmpty();
    }

    [Fact]
    public async Task Module_contexts_and_the_hosts_own_connections_share_one_pool()
    {
        // D156: before, EF made a pool of its own beside the host's data source, and a login's
        // connections in a process could reach twice its Maximum Pool Size.
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");

        (Guid tenant, _) = await SeedTenantAndOrgAsync("share");
        string connection = PoolOfOne("bt-pool-share");
        NpgsqlDataSource host = Provider(connection).GetRequiredService<NpgsqlDataSource>();

        await using (NpgsqlConnection held = await host.OpenConnectionAsync(Ct))
        {
            // The pool's one connection is held, so a module context waits for it, and gives up.
            await using AsyncServiceScope scope = Scope(tenant, connection);
            OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();
            Exception refused = await Should.ThrowAsync<Exception>(() => db.InTransactionAsync(ct => db.Listings.CountAsync(ct), Ct));
            Flatten(refused).ShouldContain(e => e is NpgsqlException && e.Message.Contains("pool", StringComparison.OrdinalIgnoreCase));
        }

        await using (AsyncServiceScope scope = Scope(tenant, connection))
        {
            OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();
            (await db.InTransactionAsync(ct => db.Listings.CountAsync(ct), Ct)).ShouldBe(0);
        }

        // One physical connection: EF had the very one the host gave back.
        await using NpgsqlConnection super = await Sql.OpenAsync(database.ConnectionString, Ct);
        int open = await Sql.ScalarAsync<int>(super, null,
            "select count(*)::int from pg_stat_activity where application_name = 'bt-pool-share'", []);
        open.ShouldBe(1);
        Provider(connection).GetRequiredService<DataSources>().Count.ShouldBe(1);
    }

    private static IEnumerable<Exception> Flatten(Exception e)
    {
        for (Exception? at = e; at is not null; at = at.InnerException)
        {
            yield return at;
        }
    }

    /// <summary>The application login with a pool of one connection, waiting at most two seconds for it.</summary>
    private string PoolOfOne(string application) =>
        new NpgsqlConnectionStringBuilder(AppConnection())
        {
            MaxPoolSize = 1,
            Timeout = 2,
            ApplicationName = application,
        }.ConnectionString;

    [Fact]
    public async Task Projected_rows_written_through_ef_are_found_by_the_sql_finder()
    {
        // The whole read path end to end: projector, writer, then the finder that families use.
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");

        (Guid tenant, Guid org) = await SeedTenantAndOrgAsync("pipeline");
        Guid listing = UuidV7.NewId();

        await using (AsyncServiceScope scope = Scope(tenant))
        {
            OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();
            var writer = new ListingSearchWriter(db, SystemClock.Instance);

            ListingRecord record = NewListing(listing, tenant, org);
            record.Title = "Marine biology club";
            record.Summary = "Study tide pools and coastal ecosystems.";

            IReadOnlyList<ListingSearchRow> rows = ListingSearchProjector.Project(new ProjectionSource
            {
                ListingId = listing,
                OrganisationId = org,
                OrganisationName = "Shoreline Science",
                IsPublished = true,
                PublishedAt = DateTimeOffset.UtcNow,
                Facets = new FacetInput { Kind = ListingKind.Program, OrganisationId = org, AgeMin = 12, AgeMax = 16 },
                Title = record.Title,
                Slug = record.Slug,
                Summary = record.Summary,
                Sites = [new SiteSource(UuidV7.NewId(), null, new Coordinate(41.03, -73.76))],
                OccurrenceStarts = [DateTimeOffset.UtcNow.AddDays(3)],
                OccurrenceEnds = [DateTimeOffset.UtcNow.AddDays(3).AddHours(1)],
                IsFree = true,
            });

            await db.InTransactionAsync(async ct =>
            {
                db.Listings.Add(record);
                await db.SaveChangesAsync(ct);
                await writer.ReplaceAsync(tenant, listing, rows, Locale.TextSearchEnglish, ct);
                return 0;
            }, Ct);
        }

        await EnsureFinderMembershipAsync();
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(AppConnection());
        FinderPage page = await new SqlListingFinder(source, BrightTime.SharedKernel.Time.SystemClock.Instance).SearchAsync(new SearchQuery
        {
            TenantId = tenant,
            Text = "tide pools",
            TextSearchConfig = Locale.TextSearchEnglish,
            AllFacets = ["age:14"],
            PageSize = new PageSize(10),
        }, Ct);

        page.Items.Select(i => i.ListingId.Value).ShouldBe([listing]);
    }

    [Fact]
    public async Task Replacing_a_listings_rows_leaves_no_stale_row_behind()
    {
        // A site removed from a listing must disappear from search, not linger.
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");

        (Guid tenant, Guid org) = await SeedTenantAndOrgAsync("replace");
        Guid listing = UuidV7.NewId();

        await using AsyncServiceScope scope = Scope(tenant);
        OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();
        var writer = new ListingSearchWriter(db, SystemClock.Instance);

        ProjectionSource twoSites = new()
        {
            ListingId = listing,
            OrganisationId = org,
            OrganisationName = "Org",
            IsPublished = true,
            Facets = new FacetInput { Kind = ListingKind.Program, OrganisationId = org },
            Title = "Two sites",
            Slug = "two-sites-" + listing.ToString("N"),
            Summary = "Then one.",
            Sites =
            [
                new SiteSource(UuidV7.NewId(), null, new Coordinate(41.03, -73.76)),
                new SiteSource(UuidV7.NewId(), null, new Coordinate(41.05, -73.80)),
            ],
        };

        int remaining = await db.InTransactionAsync(async ct =>
        {
            db.Listings.Add(NewListing(listing, tenant, org));
            await db.SaveChangesAsync(ct);
            await writer.ReplaceAsync(tenant, listing, ListingSearchProjector.Project(twoSites), Locale.TextSearchEnglish, ct);
            await writer.ReplaceAsync(tenant, listing, ListingSearchProjector.Project(twoSites with { Sites = [twoSites.Sites[0]] }), Locale.TextSearchEnglish, ct);
            return await db.ListingSearch.CountAsync(r => r.ListingId == listing, ct);
        }, Ct);

        remaining.ShouldBe(1);
    }

    private static ListingRecord NewListing(Guid id, Guid tenant, Guid org) => new()
    {
        Id = id,
        TenantId = tenant,
        OrgId = org,
        Kind = "program",
        Slug = "ef-" + id.ToString("N"),
        Title = "EF listing",
        Summary = "Written through the module context.",
        RegistrationMode = "external",
        ExternalUrl = "https://example.org/register",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private async Task<int> CountListingAsync(Guid tenant, Guid listing)
    {
        await using AsyncServiceScope scope = Scope(tenant);
        OpportunitiesDbContext db = scope.ServiceProvider.GetRequiredService<OpportunitiesDbContext>();
        return await db.InTransactionAsync(ct => db.Listings.CountAsync(l => l.Id == listing, ct), Ct);
    }

    // One provider per database, as a host has one: each provider owns its pools (D156).
    private static readonly ConcurrentDictionary<string, ServiceProvider> Providers = new(StringComparer.Ordinal);

    /// <summary>The services a host composes on one login: its data source, and a module context.</summary>
    private static ServiceProvider Provider(string connection) =>
        Providers.GetOrAdd(connection, static connection =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddScoped<TenantContext>();
            services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
            services.AddDataSource(connection);
            services.AddBrightTimeDbContext<OpportunitiesDbContext>(
                connection, OpportunitiesDbContext.SchemaName, OpportunitiesDbContext.MigrationsHistoryTable);
            return services.BuildServiceProvider();
        });

    /// <summary>A request scope as the host builds one: tenant set, context with its interceptors.</summary>
    private AsyncServiceScope Scope(Guid tenant) => Scope(tenant, AppConnection());

    private static AsyncServiceScope Scope(Guid tenant, string connection)
    {
        AsyncServiceScope scope = Provider(connection).CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>()
            .SetTenant(new TenantId(tenant), TimeZoneInfo.Utc, Locale.English);
        return scope;
    }

    private string AppConnection() =>
        new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Username = AppLogin,
            Password = AppPassword,
        }.ConnectionString;

    private async Task<(Guid Tenant, Guid Org)> SeedTenantAndOrgAsync(string label)
    {
        Guid tenant = UuidV7.NewId();
        Guid org = UuidV7.NewId();

        await using NpgsqlConnection connection = await Sql.OpenAsync(database.ConnectionString, Ct);
        await Sql.ExecAsync(connection, null,
            """
            do $$ begin
              if not exists (select from pg_roles where rolname = 'bt_app_login') then
                create role bt_app_login login password 'bt-test-only' in role brighttime_app;
              end if;
            end $$;
            """, []);
        await Sql.SeedTenantAsync(connection, tenant, label + "-" + tenant.ToString("N"));
        await Sql.ExecAsync(connection, null,
            "insert into directory.organisation (id, tenant_id, legal_name, display_name, slug, org_kind) " +
            "values (@o, @t, 'Org', 'Org', @s, 'nonprofit')",
            [("o", org), ("t", tenant), ("s", "org-" + org.ToString("N"))]);

        return (tenant, org);
    }

    private async Task EnsureFinderMembershipAsync()
    {
        await using NpgsqlConnection connection = await Sql.OpenAsync(database.ConnectionString, Ct);
        await Sql.ExecAsync(connection, null, "grant brighttime_finder to bt_app_login", []);
    }
}

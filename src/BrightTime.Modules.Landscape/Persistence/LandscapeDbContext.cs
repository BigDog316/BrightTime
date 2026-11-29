using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;

namespace BrightTime.Modules.Landscape.Persistence;

// The landscape tables (db/schema/90-landscape.sql). M7 starts with the asset inventory (D137);
// field collection, surveys and the supply-and-need layers map their tables when they come.

/// <summary><c>landscape.asset</c>: a community asset, proposed until an organiser verifies it.</summary>
public sealed class AssetRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public string AssetKind { get; set; } = "";

    public string Name { get; set; } = "";

    public Guid? OperatorOrgId { get; set; }

    public string? AddressLine1 { get; set; }

    public string? Locality { get; set; }

    public string? PostalCode { get; set; }

    /// <summary>Longitude and latitude (SRID 4326), as the database's <c>geography(Point)</c>.</summary>
    public Point Location { get; set; } = default!;

    public Guid? NeighbourhoodId { get; set; }

    public string? Phone { get; set; }

    public string? WebsiteUrl { get; set; }

    public string Status { get; set; } = "";

    public string Confidence { get; set; } = "";

    public string Source { get; init; } = "";

    public string? SourceRef { get; init; }

    public DateTimeOffset? FirstObservedAt { get; set; }

    public DateTimeOffset? LastObservedAt { get; set; }

    public Guid? VerifiedBy { get; set; }

    public DateTimeOffset? VerifiedAt { get; set; }

    public DateTimeOffset? ClosedAt { get; set; }

    public Guid? CreatedBy { get; init; }

    public string? ReviewNote { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary><c>landscape.asset_feature</c>: a feature an asset has, from the <c>asset_feature</c> vocabulary.</summary>
public sealed class AssetFeatureRecord
{
    public Guid AssetId { get; init; }

    public Guid TermId { get; init; }

    public string? ValueText { get; init; }

    public bool? ValueBool { get; init; }

    public decimal? ValueNumber { get; init; }

    public DateTimeOffset? ObservedAt { get; init; }
}

/// <summary><c>landscape.asset_photo</c>: a photo of an asset, private until an organiser approves it.</summary>
public sealed class AssetPhotoRecord
{
    public Guid Id { get; init; }

    public Guid AssetId { get; set; }

    public Guid MediaId { get; init; }

    public string? Caption { get; init; }

    public DateTimeOffset? TakenAt { get; init; }

    public string ReviewState { get; set; } = "";

    public Guid? ReviewedBy { get; set; }

    public DateTimeOffset? ReviewedAt { get; set; }

    public string? RejectReason { get; init; }

    public Guid? UploadedBy { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary><c>landscape.asset_merge</c>: one asset merged into another.</summary>
public sealed class AssetMergeRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid KeptAssetId { get; init; }

    public Guid MergedAssetId { get; init; }

    public Guid? MergedBy { get; init; }

    public DateTimeOffset MergedAt { get; init; }
}

/// <summary>The Landscape module's context (M7): the asset inventory (D137).</summary>
public sealed class LandscapeDbContext(DbContextOptions<LandscapeDbContext> options, ITenantContext tenantContext)
    : BrightTimeDbContext(options, tenantContext)
{
    public const string SchemaName = "landscape";
    public const string MigrationsHistoryTable = "__ef_migrations_landscape";

    public override string Schema => SchemaName;

    public DbSet<AssetRecord> Assets => Set<AssetRecord>();

    public DbSet<AssetFeatureRecord> AssetFeatures => Set<AssetFeatureRecord>();

    public DbSet<AssetPhotoRecord> AssetPhotos => Set<AssetPhotoRecord>();

    public DbSet<AssetMergeRecord> AssetMerges => Set<AssetMergeRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<AssetRecord>(b =>
        {
            b.ToTable("asset");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            // geography, not geometry: ST_DWithin on geography is metres.
            b.Property(x => x.Location).HasColumnType("geography (Point, 4326)");
            b.HasIndex(x => new { x.TenantId, x.Source, x.SourceRef }).IsUnique();
        });

        modelBuilder.Entity<AssetFeatureRecord>(b =>
        {
            b.ToTable("asset_feature");
            b.HasKey(x => new { x.AssetId, x.TermId });
        });

        modelBuilder.Entity<AssetPhotoRecord>(b =>
        {
            b.ToTable("asset_photo");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.AssetId, x.MediaId }).IsUnique();
        });

        modelBuilder.Entity<AssetMergeRecord>(b =>
        {
            b.ToTable("asset_merge");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => x.MergedAssetId).IsUnique();
        });

        modelBuilder.ApplySnakeCaseNames();
    }
}

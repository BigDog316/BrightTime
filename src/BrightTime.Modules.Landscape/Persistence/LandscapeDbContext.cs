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

/// <summary><c>landscape.field_campaign</c> (D138): a field collection campaign, planning, active, paused or closed.</summary>
public sealed class FieldCampaignRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public string Name { get; set; } = "";

    public string? ProtocolMd { get; set; }

    public DateOnly StartsOn { get; set; }

    public DateOnly? EndsOn { get; set; }

    public string[] TargetAssetKinds { get; set; } = [];

    public bool RequiresPhoto { get; set; }

    public short MinCollectorAge { get; set; }

    public string Status { get; set; } = "";

    public Guid? CreatedBy { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary><c>landscape.field_assignment</c> (D138): a collector sent to a neighbourhood for a campaign, with their supervisor.</summary>
public sealed class FieldAssignmentRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid CampaignId { get; init; }

    public Guid CollectorUserId { get; init; }

    public Guid? SupervisorUserId { get; set; }

    /// <summary>Kept for a drawn area; D138 assigns whole neighbourhoods, so it's null.</summary>
    public MultiPolygon? Area { get; init; }

    public Guid? NeighbourhoodId { get; init; }

    public string State { get; set; } = "";

    public DateTimeOffset AssignedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; set; }

    public Guid? AssignedBy { get; init; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? SubmittedAt { get; set; }

    public string? ReviewNote { get; set; }
}

/// <summary><c>landscape.field_observation</c> (D138): what a collector recorded at a place, synced from their device.</summary>
public sealed class FieldObservationRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid CampaignId { get; init; }

    public Guid? AssignmentId { get; init; }

    public Guid CollectorUserId { get; init; }

    public Guid? AssetId { get; set; }

    public string ObservationKind { get; init; } = "";

    public string? NameObserved { get; init; }

    public string Payload { get; init; } = "{}";

    public Point Location { get; init; } = default!;

    public decimal? AccuracyM { get; init; }

    public DateTimeOffset CapturedAt { get; init; }

    public string? DeviceId { get; init; }

    public Guid? ClientRecordId { get; init; }

    public DateTimeOffset ReceivedAt { get; init; }

    public string ReviewState { get; set; } = "";

    public Guid? ReviewedBy { get; set; }

    public DateTimeOffset? ReviewedAt { get; set; }

    public string? ReviewNote { get; set; }

    public string? AssetKind { get; init; }

    public Guid[] Features { get; init; } = [];

    public string? Note { get; init; }

    public Guid? PhotoMediaId { get; set; }
}

/// <summary><c>landscape.survey</c> (D140): a survey the county writes, its questions as json.</summary>
public sealed class SurveyRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public string SurveyKind { get; set; } = "";

    public string Title { get; set; } = "";

    public string? IntroMd { get; set; }

    /// <summary><c>{ "questions": [...] }</c>.</summary>
    public string Definition { get; set; } = "{\"questions\":[]}";

    public bool IsAnonymous { get; set; } = true;

    public string TargetAudience { get; set; } = "";

    public Guid? OrgId { get; init; }

    public Guid? ListingId { get; init; }

    public DateTimeOffset? OpensAt { get; set; }

    public DateTimeOffset? ClosesAt { get; set; }

    public string Status { get; set; } = "";

    public Guid? CreatedBy { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary><c>landscape.survey_response</c> (D140): one response, never naming who gave it.</summary>
public sealed class SurveyResponseRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid SurveyId { get; init; }

    public Guid? RespondentUserId { get; init; }

    public byte[]? RespondentTokenHash { get; init; }

    public Guid? NeighbourhoodId { get; init; }

    public string? AgeBand { get; init; }

    public string? Locale { get; init; }

    public string Answers { get; init; } = "{}";

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? SubmittedAt { get; init; }
}

/// <summary><c>landscape.survey_answer</c> (D140): one question's answer.</summary>
public sealed class SurveyAnswerRecord
{
    public Guid ResponseId { get; init; }

    public string QuestionKey { get; init; } = "";

    public string? ValueText { get; init; }

    public decimal? ValueNumber { get; init; }

    public bool? ValueBool { get; init; }

    public string[]? ValueChoices { get; init; }
}

/// <summary><c>landscape.reported_barrier</c> (D140): a barrier a response chose.</summary>
public sealed class ReportedBarrierRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid? ResponseId { get; init; }

    public Guid? NeighbourhoodId { get; init; }

    public string BarrierKind { get; init; } = "";

    public short? Severity { get; init; }

    public string? AgeBand { get; init; }

    public DateTimeOffset ReportedAt { get; init; }
}

/// <summary>The Landscape module's context (M7): the asset inventory (D137), field collection (D138) and surveys (D140).</summary>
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

    public DbSet<FieldCampaignRecord> FieldCampaigns => Set<FieldCampaignRecord>();

    public DbSet<FieldAssignmentRecord> FieldAssignments => Set<FieldAssignmentRecord>();

    public DbSet<FieldObservationRecord> FieldObservations => Set<FieldObservationRecord>();

    public DbSet<SurveyRecord> Surveys => Set<SurveyRecord>();

    public DbSet<SurveyResponseRecord> SurveyResponses => Set<SurveyResponseRecord>();

    public DbSet<SurveyAnswerRecord> SurveyAnswers => Set<SurveyAnswerRecord>();

    public DbSet<ReportedBarrierRecord> ReportedBarriers => Set<ReportedBarrierRecord>();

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

        modelBuilder.Entity<FieldCampaignRecord>(b =>
        {
            b.ToTable("field_campaign");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<FieldAssignmentRecord>(b =>
        {
            b.ToTable("field_assignment");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Area).HasColumnType("geography (MultiPolygon, 4326)");
            b.HasIndex(x => new { x.CampaignId, x.CollectorUserId, x.NeighbourhoodId }).IsUnique();
        });

        modelBuilder.Entity<FieldObservationRecord>(b =>
        {
            b.ToTable("field_observation");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Location).HasColumnType("geography (Point, 4326)");
            b.Property(x => x.Payload).HasColumnType("jsonb");
            b.Property(x => x.AccuracyM).HasPrecision(7, 2);
            b.HasIndex(x => new { x.DeviceId, x.ClientRecordId }).IsUnique();
        });

        modelBuilder.Entity<SurveyRecord>(b =>
        {
            b.ToTable("survey");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Definition).HasColumnType("jsonb");
        });

        modelBuilder.Entity<SurveyResponseRecord>(b =>
        {
            b.ToTable("survey_response");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Answers).HasColumnType("jsonb");
        });

        modelBuilder.Entity<SurveyAnswerRecord>(b =>
        {
            b.ToTable("survey_answer");
            b.HasKey(x => new { x.ResponseId, x.QuestionKey });
        });

        modelBuilder.Entity<ReportedBarrierRecord>(b =>
        {
            b.ToTable("reported_barrier");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
        });

        modelBuilder.ApplySnakeCaseNames();
    }
}

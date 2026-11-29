using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Workforce.Persistence;

// The workforce tables (db/schema/80-workforce.sql). M6 starts with mentors (D129): their
// profiles and the hours they're free; training (D130), the gig board (D131 to D133) and the
// curriculum library (D134) followed.

/// <summary>A mentor's profile (<c>workforce.mentor_profile</c>): one per person, county-wide.</summary>
public sealed class MentorProfileRecord
{
    public Guid UserId { get; init; }

    public Guid TenantId { get; init; }

    /// <summary>The name organisations' staff find them by (D129).</summary>
    public string? DisplayName { get; set; }

    public string? Headline { get; set; }

    public string? Bio { get; set; }

    /// <summary>The schema's, unused so far: a picture waits for the media library's private copies.</summary>
    public Guid? AvatarMediaId { get; set; }

    /// <summary>Codes of the county's <c>language</c> terms.</summary>
    public string[] Languages { get; set; } = [];

    /// <summary>The county's <c>skill</c> terms.</summary>
    public Guid[] SkillTermIds { get; set; } = [];

    public Guid? HomeNeighbourhoodId { get; set; }

    public int? MaxTravelM { get; set; }

    public bool WillingVirtual { get; set; } = true;

    public short? WeeklyHoursSought { get; set; }

    public required string Status { get; set; }

    public bool IsSearchable { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A time a mentor is usually free (<c>workforce.mentor_availability</c>), in the county's time.</summary>
public sealed class MentorAvailabilityRecord
{
    public Guid Id { get; init; }

    public Guid MentorUserId { get; init; }

    /// <summary>0 for Sunday to 6 for Saturday.</summary>
    public short DayOfWeek { get; init; }

    public TimeOnly StartsAtLocal { get; init; }

    public TimeOnly EndsAtLocal { get; init; }

    /// <summary>The schema's, unused so far: availability is the usual week.</summary>
    public DateOnly? EffectiveFrom { get; init; }

    public DateOnly? EffectiveTo { get; init; }
}

/// <summary>A course in the county's training catalogue (<c>workforce.course</c>, D130).</summary>
public sealed class CourseRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    /// <summary>The schema's, unused so far: the county writes courses, not organisations.</summary>
    public Guid? OrgId { get; init; }

    public required string Slug { get; set; }

    public required string Title { get; set; }

    public string? Summary { get; set; }

    public string? ProviderName { get; set; }

    public required string Delivery { get; set; }

    public decimal? Hours { get; set; }

    /// <summary>How long a completion counts; null for good.</summary>
    public short? ValidityMonths { get; set; }

    /// <summary>The schema's, unused so far: a badge for finishing waits on Learning.</summary>
    /// <summary>The county's badge for completing it (D135); null when none is awarded.</summary>
    public Guid? BadgeClassId { get; set; }

    public required string Status { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? PublishedAt { get; set; }
}

/// <summary>One unit of a course (<c>workforce.course_unit</c>), in order.</summary>
public sealed class CourseUnitRecord
{
    public Guid Id { get; init; }

    public Guid CourseId { get; init; }

    public short SortOrder { get; init; }

    public required string Title { get; init; }

    public string? BodyMd { get; init; }

    /// <summary>The schema's, unused so far: a unit's file.</summary>
    public Guid? MediaId { get; init; }

    public string? ExternalUrl { get; init; }

    public short? Minutes { get; init; }
}

/// <summary>Someone taking a course (<c>workforce.course_enrollment</c>): when they started, finished, and until when it counts.</summary>
public sealed class CourseEnrollmentRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid CourseId { get; init; }

    public Guid UserId { get; init; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>The schema's, unused so far: courses have no quiz.</summary>
    public decimal? Score { get; init; }

    public Guid? CertificateMediaId { get; init; }

    public DateOnly? ExpiresOn { get; set; }

    /// <summary>The expiry the last notice was for (D136).</summary>
    public DateOnly? ExpiryNoticeFor { get; set; }

    /// <summary><c>expiring</c> or <c>lapsed</c>: the last notice sent.</summary>
    public string? ExpiryNotice { get; set; }
}

/// <summary>A unit someone has done (<c>workforce.course_unit_progress</c>).</summary>
public sealed class CourseUnitProgressRecord
{
    public Guid CourseEnrollmentId { get; init; }

    public Guid UnitId { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>A course the county requires of a role (<c>workforce.training_requirement</c>).</summary>
public sealed class TrainingRequirementRecord
{
    public Guid TenantId { get; init; }

    public required string AppliesTo { get; init; }

    public Guid CourseId { get; init; }

    public bool IsBlocking { get; set; } = true;

    public short GraceDays { get; set; }
}

/// <summary>A role an organisation offers mentors (<c>workforce.gig</c>, D131).</summary>
public sealed class GigRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid OrgId { get; init; }

    /// <summary>The schema's, unused so far: a gig at one of the organisation's sites.</summary>
    public Guid? SiteId { get; init; }

    /// <summary>The schema's, unused so far: the listing the gig serves.</summary>
    public Guid? ListingId { get; init; }

    public required string Title { get; set; }

    public required string Description { get; set; }

    public required string CompensationKind { get; set; }

    public int? PayRateCents { get; set; }

    public string? PayUnit { get; set; }

    public int? StipendCents { get; set; }

    public decimal? HoursPerWeek { get; set; }

    public DateOnly? StartsOn { get; set; }

    public DateOnly? EndsOn { get; set; }

    public short Openings { get; set; } = 1;

    public short FilledCount { get; set; }

    public Guid[] RequiredSkillTermIds { get; set; } = [];

    /// <summary>The schema's, unused so far: the county's required clearances apply to every gig.</summary>
    public string[] RequiredClearances { get; set; } = [];

    public Guid[] RequiredCourseIds { get; set; } = [];

    public short MinAge { get; set; } = 18;

    public bool IsVirtual { get; set; }

    public Guid? NeighbourhoodId { get; set; }

    public required string Status { get; set; }

    public DateTimeOffset? ClosesAt { get; set; }

    public Guid? CreatedBy { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A mentor's application for a gig (<c>workforce.gig_application</c>), with the match as it stood when they applied.</summary>
public sealed class GigApplicationRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid GigId { get; init; }

    public Guid MentorUserId { get; init; }

    public string? CoverNote { get; set; }

    public decimal? MatchScore { get; set; }

    /// <summary>The match's factors, as JSON (D131's <c>MatchExplanation</c>).</summary>
    public string MatchExplanation { get; set; } = "{}";

    public required string State { get; set; }

    public DateTimeOffset AppliedAt { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    public Guid? DecidedBy { get; set; }

    public string? DecisionNote { get; set; }
}

/// <summary>
/// A mentor on a gig (<c>workforce.gig_assignment</c>, D132): started from an accepted offer once
/// both gates hold, and suspended when one stops holding. <see cref="SuspendedFor"/> names the
/// gates that failed (<c>clearance</c>, <c>training</c>).
/// </summary>
public sealed class GigAssignmentRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid GigId { get; init; }

    public Guid MentorUserId { get; init; }

    public Guid OrgId { get; init; }

    public Guid? ApplicationId { get; init; }

    public DateOnly StartedOn { get; set; }

    public DateOnly? EndedOn { get; set; }

    public required string Status { get; set; }

    public DateTimeOffset? ClearanceVerifiedAt { get; set; }

    public DateTimeOffset? TrainingVerifiedAt { get; set; }

    public Guid? StartedBy { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? SuspendedAt { get; set; }

    public string[] SuspendedFor { get; set; } = [];

    public Guid? EndedBy { get; set; }

    public string? EndNote { get; set; }
}

/// <summary><c>workforce.hours_log</c> (D133): hours a mentor logged on an assignment, pending, approved or rejected.</summary>
public sealed class HoursLogRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid AssignmentId { get; init; }

    public DateOnly WorkedOn { get; set; }

    public short Minutes { get; set; }

    public string? Activity { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset SubmittedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid? ApprovedBy { get; set; }

    public DateTimeOffset? ApprovedAt { get; set; }

    public Guid? RejectedBy { get; set; }

    public DateTimeOffset? RejectedAt { get; set; }

    public string? RejectedReason { get; set; }
}

/// <summary><c>workforce.curriculum</c> (D134): a curriculum an organisation (or the county) writes and the county vets.</summary>
public sealed class CurriculumRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public string Slug { get; set; } = "";

    public string Title { get; set; } = "";

    public string? Summary { get; set; }

    public Guid[] SubjectTermIds { get; set; } = [];

    public short? AgeMin { get; set; }

    public short? AgeMax { get; set; }

    public decimal? TotalHours { get; set; }

    public short SessionCount { get; set; }

    public string Licence { get; set; } = "";

    public Guid? AuthorOrgId { get; init; }

    public string ReviewState { get; set; } = "";

    public string? ReviewNote { get; set; }

    public Guid? SubmittedBy { get; set; }

    public DateTimeOffset? SubmittedAt { get; set; }

    public Guid? ReviewedBy { get; set; }

    public DateTimeOffset? ReviewedAt { get; set; }

    public string Status { get; set; } = "";

    public DateTimeOffset? PublishedAt { get; set; }

    public Guid? CreatedBy { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary><c>workforce.curriculum_session</c>: one session of a curriculum, in order.</summary>
public sealed class CurriculumSessionRecord
{
    public Guid Id { get; init; }

    public Guid CurriculumId { get; init; }

    public short SortOrder { get; init; }

    public string Title { get; init; } = "";

    public string? ObjectivesMd { get; init; }

    public string? PlanMd { get; init; }

    public short? Minutes { get; init; }
}

/// <summary><c>workforce.curriculum_resource</c>: a link for the whole curriculum or one session (D134: links only).</summary>
public sealed class CurriculumResourceRecord
{
    public Guid Id { get; init; }

    public Guid CurriculumId { get; init; }

    public Guid? SessionId { get; init; }

    public short SortOrder { get; init; }

    public string Label { get; init; } = "";

    public Guid? MediaId { get; init; }

    public string? ExternalUrl { get; init; }

    public string ResourceKind { get; init; } = "";
}

/// <summary><c>workforce.curriculum_adoption</c>: an organisation using a vetted curriculum, perhaps for one of its listings.</summary>
public sealed class CurriculumAdoptionRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid CurriculumId { get; init; }

    public Guid OrgId { get; init; }

    public Guid? ListingId { get; init; }

    public Guid? AdoptedBy { get; init; }

    public DateTimeOffset AdoptedAt { get; init; }

    public string? Note { get; init; }
}

/// <summary>The Workforce module's context (M6): mentors (D129), training (D130), the gig board (D131), assignments (D132), hours (D133) and the curriculum library (D134).</summary>
public sealed class WorkforceDbContext(DbContextOptions<WorkforceDbContext> options, ITenantContext tenantContext)
    : BrightTimeDbContext(options, tenantContext)
{
    public const string SchemaName = "workforce";
    public const string MigrationsHistoryTable = "__ef_migrations_workforce";

    public override string Schema => SchemaName;

    public DbSet<MentorProfileRecord> MentorProfiles => Set<MentorProfileRecord>();

    public DbSet<MentorAvailabilityRecord> MentorAvailability => Set<MentorAvailabilityRecord>();

    public DbSet<CourseRecord> Courses => Set<CourseRecord>();

    public DbSet<CourseUnitRecord> CourseUnits => Set<CourseUnitRecord>();

    public DbSet<CourseEnrollmentRecord> CourseEnrollments => Set<CourseEnrollmentRecord>();

    public DbSet<CourseUnitProgressRecord> UnitProgress => Set<CourseUnitProgressRecord>();

    public DbSet<TrainingRequirementRecord> TrainingRequirements => Set<TrainingRequirementRecord>();

    public DbSet<GigRecord> Gigs => Set<GigRecord>();

    public DbSet<GigApplicationRecord> GigApplications => Set<GigApplicationRecord>();

    public DbSet<GigAssignmentRecord> GigAssignments => Set<GigAssignmentRecord>();

    public DbSet<HoursLogRecord> Hours => Set<HoursLogRecord>();

    public DbSet<CurriculumRecord> Curricula => Set<CurriculumRecord>();

    public DbSet<CurriculumSessionRecord> CurriculumSessions => Set<CurriculumSessionRecord>();

    public DbSet<CurriculumResourceRecord> CurriculumResources => Set<CurriculumResourceRecord>();

    public DbSet<CurriculumAdoptionRecord> CurriculumAdoptions => Set<CurriculumAdoptionRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<MentorProfileRecord>(b =>
        {
            b.ToTable("mentor_profile");
            b.HasKey(x => x.UserId);
            b.Property(x => x.UserId).ValueGeneratedNever();
            b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<MentorAvailabilityRecord>(b =>
        {
            b.ToTable("mentor_availability");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.MentorUserId, x.DayOfWeek });
        });

        modelBuilder.Entity<CourseRecord>(b =>
        {
            b.ToTable("course");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Slug).HasColumnType("citext");
            b.Property(x => x.Hours).HasPrecision(5, 2);
            b.HasIndex(x => new { x.TenantId, x.Slug }).IsUnique();
        });

        modelBuilder.Entity<CourseUnitRecord>(b =>
        {
            b.ToTable("course_unit");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.CourseId, x.SortOrder }).IsUnique();
        });

        modelBuilder.Entity<CourseEnrollmentRecord>(b =>
        {
            b.ToTable("course_enrollment");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Score).HasPrecision(5, 2);
            b.HasIndex(x => new { x.CourseId, x.UserId }).IsUnique();
        });

        modelBuilder.Entity<CourseUnitProgressRecord>(b =>
        {
            b.ToTable("course_unit_progress");
            b.HasKey(x => new { x.CourseEnrollmentId, x.UnitId });
        });

        modelBuilder.Entity<TrainingRequirementRecord>(b =>
        {
            b.ToTable("training_requirement");
            b.HasKey(x => new { x.TenantId, x.AppliesTo, x.CourseId });
        });

        modelBuilder.Entity<GigRecord>(b =>
        {
            b.ToTable("gig");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.HoursPerWeek).HasPrecision(4, 1);
            b.HasIndex(x => x.OrgId);
        });

        modelBuilder.Entity<GigApplicationRecord>(b =>
        {
            b.ToTable("gig_application");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.MatchScore).HasPrecision(5, 2);
            b.Property(x => x.MatchExplanation).HasColumnType("jsonb");
            b.HasIndex(x => new { x.GigId, x.MentorUserId }).IsUnique();
        });

        modelBuilder.Entity<GigAssignmentRecord>(b =>
        {
            b.ToTable("gig_assignment");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => x.ApplicationId).IsUnique();
            b.HasIndex(x => x.GigId);
            b.HasIndex(x => x.MentorUserId);
        });

        modelBuilder.Entity<HoursLogRecord>(b =>
        {
            b.ToTable("hours_log");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.AssignmentId, x.WorkedOn, x.Activity }).IsUnique();
        });

        modelBuilder.Entity<CurriculumRecord>(b =>
        {
            b.ToTable("curriculum");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Slug).HasColumnType("citext");
            b.Property(x => x.TotalHours).HasPrecision(6, 2);
            b.HasIndex(x => new { x.TenantId, x.Slug }).IsUnique();
            b.HasIndex(x => x.AuthorOrgId);
        });

        modelBuilder.Entity<CurriculumSessionRecord>(b =>
        {
            b.ToTable("curriculum_session");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.CurriculumId, x.SortOrder }).IsUnique();
        });

        modelBuilder.Entity<CurriculumResourceRecord>(b =>
        {
            b.ToTable("curriculum_resource");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => new { x.CurriculumId, x.SortOrder }).IsUnique();
        });

        modelBuilder.Entity<CurriculumAdoptionRecord>(b =>
        {
            b.ToTable("curriculum_adoption");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => x.OrgId);
            b.HasIndex(x => x.ListingId);
        });

        modelBuilder.ApplySnakeCaseNames();
    }
}

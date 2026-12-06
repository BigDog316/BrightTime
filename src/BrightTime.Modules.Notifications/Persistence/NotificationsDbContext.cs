using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Notifications.Persistence;

/// <summary><c>notify.notification</c>: one thing a person was told, shown in their inbox.</summary>
public sealed class NotificationRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid UserId { get; init; }

    public required string NotificationKind { get; init; }

    /// <summary>A catalogue key the client renders in its language, as search results' "why" is (D30).</summary>
    public required string Title { get; init; }

    public string? Body { get; init; }

    public string? DeepLink { get; init; }

    /// <summary>JSON: the title's arguments and anything the client needs to act on it.</summary>
    public string Payload { get; init; } = "{}";

    public string Priority { get; init; } = "normal";

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ReadAt { get; set; }

    public DateTimeOffset? DismissedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary><c>notify.email_digest</c>: the person chose one notification email a day (D195).</summary>
public sealed class EmailDigestRecord
{
    public Guid UserId { get; init; }

    public Guid TenantId { get; init; }

    public DateTimeOffset ChosenAt { get; init; }
}

/// <summary><c>notify.digest_item</c>: a notification waiting for its person's daily email (D195).</summary>
public sealed class DigestItemRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid UserId { get; init; }

    public required string NotificationKind { get; init; }

    /// <summary>The catalogue key the email words it with, as the push does.</summary>
    public required string TitleKey { get; init; }

    /// <summary>JSON: the title's arguments.</summary>
    public string Arguments { get; init; } = "{}";

    public string? DeepLink { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary><c>notify.preference</c>: whether one kind arrives on one channel, and its quiet hours.</summary>
public sealed class PreferenceRecord
{
    public Guid UserId { get; init; }

    public Guid TenantId { get; init; }

    public required string NotificationKind { get; init; }

    public required string Channel { get; init; }

    public bool IsEnabled { get; set; } = true;

    public TimeOnly? QuietFromLocal { get; set; }

    public TimeOnly? QuietToLocal { get; set; }
}

/// <summary>
/// <c>notify.push_device</c>: a phone that may be sent pushes. The token is stored encrypted, and
/// found by a keyed hash, never in the clear.
/// </summary>
public sealed class PushDeviceRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid UserId { get; set; }

    public required string PlatformKind { get; set; }

    public required byte[] TokenHash { get; init; }

    public required byte[] TokenEnc { get; set; }

    public string? AppVersion { get; set; }

    public string? OsVersion { get; set; }

    public string? Locale { get; set; }

    public DateTimeOffset RegisteredAt { get; set; }

    public DateTimeOffset? LastSeenAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary><c>notify.phone_verification</c>: a code texted to a phone, to show it's the person's (D188).</summary>
public sealed class PhoneVerificationRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid UserId { get; init; }

    /// <summary>The number's keyed hash, never the number.</summary>
    public required byte[] PhoneBlindIndex { get; init; }

    /// <summary>The code's keyed hash, bound to this row's id.</summary>
    public required byte[] CodeHash { get; init; }

    public short Attempts { get; set; }

    public DateTimeOffset SentAt { get; init; }

    public DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? VerifiedAt { get; set; }
}

/// <summary><c>notify.delivery</c>: one message on one channel, and what became of it. The address only as a keyed hash.</summary>
public sealed class DeliveryRecord
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid? NotificationId { get; init; }

    public Guid? UserId { get; init; }

    public required string Channel { get; init; }

    public string? TemplateKey { get; init; }

    public string? Locale { get; init; }

    public required byte[] AddressHash { get; init; }

    public required string Provider { get; init; }

    public string? ProviderRef { get; set; }

    public string State { get; set; } = DeliveryStates.Queued;

    public short Attempts { get; set; }

    public DateTimeOffset QueuedAt { get; init; }

    public DateTimeOffset? SentAt { get; set; }

    public DateTimeOffset? DeliveredAt { get; set; }

    public DateTimeOffset? FailedAt { get; set; }

    public string? ErrorCode { get; set; }
}

/// <summary>The states <c>ck_delivery_state</c> allows.</summary>
public static class DeliveryStates
{
    public const string Queued = "queued";
    public const string Sending = "sending";
    public const string Sent = "sent";
    public const string Delivered = "delivered";
    public const string Bounced = "bounced";
    public const string Failed = "failed";
    public const string Suppressed = "suppressed";
    public const string Cancelled = "cancelled";
}

/// <summary><c>notify.suppression_list</c>: an address nothing more is sent to on a channel, by its keyed hash.</summary>
public sealed class SuppressionRecord
{
    public Guid TenantId { get; init; }

    public required string Channel { get; init; }

    public required byte[] AddressHash { get; init; }

    public required string Reason { get; set; }

    public DateTimeOffset AddedAt { get; set; }
}

/// <summary>The reasons <c>ck_suppression_reason</c> allows.</summary>
public static class SuppressionReasons
{
    public const string StopReply = "stop_reply";
    public const string Invalid = "invalid";
}

/// <summary>The Notifications module's context: the inbox, preferences and push devices, and texts (D188).</summary>
public sealed class NotificationsDbContext(DbContextOptions<NotificationsDbContext> options, ITenantContext tenantContext)
    : BrightTimeDbContext(options, tenantContext)
{
    public const string SchemaName = "notify";
    public const string MigrationsHistoryTable = "__ef_migrations_notify";

    public override string Schema => SchemaName;

    public DbSet<NotificationRecord> Notifications => Set<NotificationRecord>();

    public DbSet<PreferenceRecord> Preferences => Set<PreferenceRecord>();

    public DbSet<PushDeviceRecord> PushDevices => Set<PushDeviceRecord>();

    public DbSet<PhoneVerificationRecord> PhoneVerifications => Set<PhoneVerificationRecord>();

    public DbSet<DeliveryRecord> Deliveries => Set<DeliveryRecord>();

    public DbSet<SuppressionRecord> Suppressions => Set<SuppressionRecord>();

    public DbSet<EmailDigestRecord> EmailDigests => Set<EmailDigestRecord>();

    public DbSet<DigestItemRecord> DigestItems => Set<DigestItemRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<NotificationRecord>(b =>
        {
            b.ToTable("notification");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Payload).HasColumnType("jsonb");
        });

        modelBuilder.Entity<PreferenceRecord>(b =>
        {
            b.ToTable("preference");
            b.HasKey(x => new { x.UserId, x.NotificationKind, x.Channel });
        });

        modelBuilder.Entity<PushDeviceRecord>(b =>
        {
            b.ToTable("push_device");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasIndex(x => x.TokenHash).IsUnique();
        });

        modelBuilder.Entity<PhoneVerificationRecord>(b =>
        {
            b.ToTable("phone_verification");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<DeliveryRecord>(b =>
        {
            b.ToTable("delivery");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<SuppressionRecord>(b =>
        {
            b.ToTable("suppression_list");
            b.HasKey(x => new { x.TenantId, x.Channel, x.AddressHash });
        });

        modelBuilder.Entity<EmailDigestRecord>(b =>
        {
            b.ToTable("email_digest");
            b.HasKey(x => x.UserId);
            b.Property(x => x.UserId).ValueGeneratedNever();
        });

        modelBuilder.Entity<DigestItemRecord>(b =>
        {
            b.ToTable("digest_item");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Arguments).HasColumnType("jsonb");
        });

        modelBuilder.ApplySnakeCaseNames();
    }
}

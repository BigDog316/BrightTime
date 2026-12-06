using BrightTime.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Infrastructure.Retention;

/// <summary>The kinds of data a tenant's retention policy names (<c>platform.retention_policy</c>, Q4, D176).</summary>
public static class DataClass
{
    public const string SearchLog = "search_log";

    public const string NotificationDelivery = "notification_delivery";

    public const string Attendance = "attendance";

    public const string Application = "application";

    public const string Message = "message";

    public const string CommunityPost = "community_post";

    public const string Media = "media";

    public const string Audit = "audit";

    public const string SurveyResponse = "survey_response";

    public const string LearnerPortfolio = "learner_portfolio";

    public const string FieldObservation = "field_observation";

    /// <summary>A household nobody has used for the period: its owner's account is deleted, after notice (D186).</summary>
    public const string Household = "household";

    /// <summary>Notifications waiting for someone's daily email, kept only if that email never went (D196).</summary>
    public const string DailyEmailItem = "daily_email_item";
}

/// <summary>
/// Forgets one data class's rows from before a moment, for the tenant in context. The module that
/// owns the rows registers it; the nightly sweep calls it with the moment the tenant's policy sets
/// (D176). A class with no pruner is kept whatever the policy says.
/// </summary>
public interface IRetentionPruner
{
    string DataClass { get; }

    /// <summary>Deletes the tenant's rows from before <paramref name="before"/>; returns how many.</summary>
    Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default);
}

/// <summary>
/// Nightly upkeep of a tenant's derived data that no retention period governs, run by the same
/// sweep after the pruners: a list rebuilt from what it's derived from, say (D197). Returns how
/// many rows it removed, audited with the pruners' counts under <see cref="Name"/>.
/// </summary>
public interface ITenantUpkeep
{
    string Name { get; }

    Task<long> RunAsync(CancellationToken cancellationToken = default);
}

public static class RetentionBatches
{
    /// <summary>Rows deleted per statement, each in its own transaction, so no prune holds locks or a snapshot for long.</summary>
    public const int Size = 5000;

    /// <summary>Runs <paramref name="deleteBatch"/> in a transaction of its own until it deletes fewer than <see cref="Size"/> rows.</summary>
    public static async Task<long> DeleteAsync(BrightTimeDbContext db, Func<CancellationToken, Task<int>> deleteBatch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(deleteBatch);
        long total = 0;
        int deleted;
        do
        {
            deleted = await db.InTransactionAsync(deleteBatch, cancellationToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted >= Size);

        return total;
    }

    public static IServiceCollection AddRetentionPruner<TPruner>(this IServiceCollection services)
        where TPruner : class, IRetentionPruner
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddScoped<IRetentionPruner, TPruner>();
    }

    /// <summary>Registers nightly upkeep the retention sweep runs for each tenant (D197).</summary>
    public static IServiceCollection AddTenantUpkeep<TUpkeep>(this IServiceCollection services)
        where TUpkeep : class, ITenantUpkeep
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddScoped<ITenantUpkeep, TUpkeep>();
    }
}

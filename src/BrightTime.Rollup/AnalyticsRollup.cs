using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Analytics;
using BrightTime.Modules.Analytics.Contracts;
using BrightTime.Modules.Analytics.Facts;
using BrightTime.Modules.Analytics.Persistence;
using BrightTime.Modules.Attendance.Contracts;
using BrightTime.Modules.Enrollment.Contracts;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Rollup;

/// <summary>What one rollup did.</summary>
public sealed record RollupResult(DateOnly From, DateOnly To, int AttendanceRecords, int ParticipationRows, int Listings);

/// <summary>
/// The nightly analytics rollup (D144). It sits outside the modules, as provider reports do: it
/// reads attendance, enrolments, seats and listings through each module's contracts and hands the
/// facts to Analytics, which pseudonymises and stores them. Analytics itself still uses only Platform
/// and Identity, as plan/01 has it, and no module reads another's tables.
/// </summary>
/// <remarks>
/// Each run rolls up the last <see cref="LookBackDays"/> days again, so corrections to attendance in
/// that time are taken in, and the first run the last <see cref="FirstLookBackDays"/>. Seats and
/// waitlists are a snapshot of today. Attendance counts as present when the young person was there
/// at all (present, late, left early) and absent when they weren't (absent, excused).
/// </remarks>
public sealed class AnalyticsRollup(
    IAttendanceQueries attendance, IEnrolmentQueries enrolments, ISupplyQueries listings, AnalyticsFacts facts, ITenantContext tenant, IClock clock)
{
    public const int LookBackDays = 14;

    public const int FirstLookBackDays = 400;

    private static readonly HashSet<string> There = new(StringComparer.Ordinal) { "present", "late", "left_early" };

    private static readonly HashSet<string> NotThere = new(StringComparer.Ordinal) { "absent", "excused" };

    public async Task<RollupResult> RunAsync(CancellationToken cancellationToken = default)
    {
        TimeZoneInfo zone = tenant.TimeZone;
        DateTimeOffset now = clock.UtcNow;
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        int back = await facts.HasParticipationAsync(cancellationToken).ConfigureAwait(false) ? LookBackDays : FirstLookBackDays;
        DateOnly from = today.AddDays(-back);
        DateOnly to = today.AddDays(1);

        IReadOnlyList<AttendanceDay> records = await attendance.BetweenAsync(Midnight(from, zone), Midnight(to, zone), cancellationToken).ConfigureAwait(false);
        Dictionary<Guid, EnrolmentPerson> people = (await enrolments.PeopleAsync([.. records.Select(r => r.EnrollmentId).Distinct()], cancellationToken).ConfigureAwait(false))
            .ToDictionary(p => p.EnrollmentId);
        IReadOnlyList<ListingSeats> seats = await enrolments.SeatsAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<Guid, ListingFacts> about = (await listings.ListingFactsAsync(
                [.. records.Select(r => r.ListingId).Concat(seats.Select(s => s.ListingId)).Distinct()], now, cancellationToken).ConfigureAwait(false))
            .ToDictionary(l => l.ListingId);

        IReadOnlyList<ParticipationInput> participation = Participation(records, people, about, zone);
        await facts.ReplaceParticipationAsync(from, to, participation, cancellationToken).ConfigureAwait(false);

        List<SeatInput> seatInputs = [.. seats
            .Where(s => about.TryGetValue(s.ListingId, out ListingFacts? l) && l.Live)
            .Select(s =>
            {
                ListingFacts l = about[s.ListingId];
                return new SeatInput(s.ListingId, l.OrgId, l.NeighbourhoodId, l.CategoryId, s.Capacity, s.Filled,
                    [.. s.Waitlisted.Select(w => new WaitingInput(w.FamilyMemberId, AnalyticsAgeBands.On(w.BirthMonth, today)))]);
            })];
        await facts.ReplaceSeatsAsync(today, seatInputs, cancellationToken).ConfigureAwait(false);
        return new RollupResult(from, to, records.Count, participation.Count, seatInputs.Count);
    }

    /// <summary>One line per young person, listing and day in the county's time, with the listing's meetings that day.</summary>
    public static IReadOnlyList<ParticipationInput> Participation(
        IReadOnlyList<AttendanceDay> records, IReadOnlyDictionary<Guid, EnrolmentPerson> people, IReadOnlyDictionary<Guid, ListingFacts> about, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(about);
        ArgumentNullException.ThrowIfNull(zone);
        DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
        Dictionary<(Guid, DateOnly), int> meetings = records
            .GroupBy(r => (r.ListingId, Day(r.OccurrenceStartsAt)))
            .ToDictionary(g => g.Key, g => g.Select(r => r.OccurrenceStartsAt).Distinct().Count());

        List<ParticipationInput> rows = [];
        foreach (IGrouping<(Guid Person, Guid Listing, DateOnly Day), AttendanceDay> g in records
            .Where(r => people.ContainsKey(r.EnrollmentId))
            .GroupBy(r => (people[r.EnrollmentId].FamilyMemberId, r.ListingId, Day(r.OccurrenceStartsAt))))
        {
            AttendanceDay first = g.First();
            ListingFacts? l = about.GetValueOrDefault(g.Key.Listing);
            int present = g.Count(r => There.Contains(r.State));
            int absent = g.Count(r => NotThere.Contains(r.State));
            if (present + absent == 0)
            {
                continue;
            }

            rows.Add(new ParticipationInput(
                g.Key.Day, g.Key.Person, g.Key.Listing, l?.OrgId ?? first.OrgId, l?.NeighbourhoodId, l?.CategoryId,
                AnalyticsAgeBands.On(people[first.EnrollmentId].BirthMonth, g.Key.Day), l?.Modality ?? "in_person",
                meetings[(g.Key.Listing, g.Key.Day)], present, absent, g.Where(r => There.Contains(r.State)).Sum(r => r.MinutesAttended ?? 0)));
        }

        return rows;
    }

    private static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone)
    {
        DateTime local = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }
}

/// <summary>The nightly rollup, at half past one in the county's time; then the next is booked.</summary>
public sealed class RollupJobHandler(AnalyticsDbContext db, TenantContext tenant, IClock clock, AnalyticsRollup rollup, BrightTime.Modules.Analytics.Research.ResearchExports research) : IJobHandler
{
    public static string JobType => "analytics.rollup";

    public static readonly TimeOnly At = new(1, 30);

    public static string KeyFor(TenantId tenant) => $"{JobType}:{tenant.Value:N}";

    public async Task ExecuteAsync(JobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        TimeZoneInfo zone = await db.InTransactionAsync(async ct =>
        {
            Guid id = tenant.TenantId.Value;
            string? name = await db.Database.SqlQuery<string>($"select timezone as \"Value\" from platform.tenant where id = {id}")
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return name is not null && TimeZoneInfo.TryFindSystemTimeZoneById(name, out TimeZoneInfo? z) ? z : TimeZoneInfo.Utc;
        }, cancellationToken).ConfigureAwait(false);
        tenant.SetTenant(tenant.TenantId, zone, tenant.Locale);
        await rollup.RunAsync(cancellationToken).ConfigureAwait(false);

        // Research extracts past their 30 days (D146): expired, their files deleted.
        await research.ExpireAsync(cancellationToken).ConfigureAwait(false);
        await db.InTransactionAsync(ct => db.EnqueueJobAsync(new JobRequest
        {
            JobType = JobType,
            TenantId = tenant.TenantId,
            UniqueKey = KeyFor(tenant.TenantId),
            RunAfter = NextRun(clock.UtcNow, zone),
        }, ct), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The next <see cref="At"/> in the county's zone after <paramref name="now"/>, in UTC.</summary>
    public static DateTimeOffset NextRun(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        DateTime local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        DateTime next = local.Date.Add(At.ToTimeSpan());
        if (next <= local)
        {
            next = next.AddDays(1);
        }

        while (zone.IsInvalidTime(next))
        {
            next = next.AddHours(1);
        }

        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUniversalTime();
    }
}

/// <summary>Books each tenant's rollup when the worker starts, to run at once; one already waiting absorbs it.</summary>
public sealed partial class RollupJobScheduler(IServiceScopeFactory scopes, NpgsqlDataSource dataSource, ILogger<RollupJobScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        List<Guid> tenants = [];
        await using (NpgsqlConnection connection = await dataSource.OpenConnectionAsync(stoppingToken).ConfigureAwait(false))
        await using (NpgsqlCommand command = new("select distinct tenant_id from platform.tenant_domain", connection))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(stoppingToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(stoppingToken).ConfigureAwait(false))
            {
                tenants.Add(reader.GetGuid(0));
            }
        }

        foreach (Guid id in tenants)
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<TenantContext>().SetTenant(new TenantId(id), TimeZoneInfo.Utc, Locale.Default);
                AnalyticsDbContext db = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
                await db.InTransactionAsync(ct => db.EnqueueJobAsync(new JobRequest
                {
                    JobType = RollupJobHandler.JobType,
                    TenantId = new TenantId(id),
                    UniqueKey = RollupJobHandler.KeyFor(new TenantId(id)),
                }, ct), stoppingToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // One tenant's failure must not stop the others'; the next start tries again.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogFailed(logger, id, ex.GetType().Name);
            }
        }
    }

    [LoggerMessage(EventId = 4801, Level = LogLevel.Error, Message = "Booking the analytics rollup failed for tenant {Tenant}: {Exception}.")]
    private static partial void LogFailed(ILogger logger, Guid tenant, string exception);
}

/// <summary>
/// An organisation's own dashboard (D145): Analytics reads it, and this fills in the listings'
/// titles, which Analytics can't see, and puts them in order.
/// </summary>
public sealed class ProviderDashboard(BrightTime.Modules.Analytics.Dashboards.EcosystemDashboard dashboard, ISupplyQueries listings, IClock clock)
{
    public async Task<Result<BrightTime.Modules.Analytics.Dashboards.DashboardView>> ReadAsync(
        Guid orgId, int? days, string? by, string locale, CancellationToken cancellationToken = default)
    {
        Result<BrightTime.Modules.Analytics.Dashboards.DashboardView> read = await dashboard.ReadForOrganisationAsync(orgId, days, by, locale, cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess || read.Value.By != AnalyticsDimensions.Listing)
        {
            return read;
        }

        Guid[] ids = [.. read.Value.Rows.Select(r => Guid.TryParse(r.Key, out Guid id) ? id : Guid.Empty).Where(id => id != Guid.Empty)];
        Dictionary<string, string> titles = ids.Length == 0 ? [] : (await listings.ListingFactsAsync(ids, clock.UtcNow, cancellationToken).ConfigureAwait(false))
            .Where(l => l.OrgId == orgId)
            .ToDictionary(l => l.ListingId.ToString(), l => l.Title, StringComparer.Ordinal);
        return Result<BrightTime.Modules.Analytics.Dashboards.DashboardView>.Success(read.Value with
        {
            Rows = [.. read.Value.Rows
                .Select(r => r with { Name = titles.GetValueOrDefault(r.Key, "") })
                .OrderBy(r => r.Name, StringComparer.CurrentCulture)],
        });
    }
}

public static class RollupServices
{
    /// <summary>The rollup itself, for any host that has the module contracts it reads (D144).</summary>
    public static IServiceCollection AddAnalyticsRollup(this IServiceCollection services)
    {
        services.AddAnalytics();
        services.AddScoped<AnalyticsRollup>();
        services.AddScoped<ProviderDashboard>();
        return services;
    }

    /// <summary>The worker's nightly rollup and its booking at start.</summary>
    public static IServiceCollection AddRollupJobs(this IServiceCollection services)
    {
        services.AddAnalyticsRollup();
        services.AddJobHandler<RollupJobHandler>();
        services.AddHostedService<RollupJobScheduler>();
        return services;
    }
}

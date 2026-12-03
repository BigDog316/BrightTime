using System.Text.RegularExpressions;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Platform.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Platform.Accessibility;

/// <summary>
/// What the accessibility statement (D169) claims, kept beside the code it's about: the standard
/// aimed at, how far the site meets it, and the day the claim was last looked at. Change
/// <see cref="Conformance"/> to <c>full</c> only once the manual audit has been done and its
/// findings fixed.
/// </summary>
public static class AccessibilityStatement
{
    public const string Standard = "WCAG 2.2";

    public const string Level = "AA";

    /// <summary><c>partial</c> or <c>full</c>; the statement's words follow it.</summary>
    public const string Conformance = "partial";

    public static DateOnly ReviewedOn { get; } = new(2026, 12, 3);
}

/// <summary>How an organiser closes a barrier report.</summary>
public static class BarrierOutcomes
{
    public const string Fixed = "fixed";
    public const string Planned = "planned";
    public const string Workaround = "workaround";
    public const string NotReproduced = "not_reproduced";
    public const string Duplicate = "duplicate";

    public static readonly string[] All = [Fixed, Planned, Workaround, NotReproduced, Duplicate];
}

/// <summary>What someone says about a barrier.</summary>
public sealed record BarrierInput(string? Page, string? WhatHappened, string? AssistiveTech, string? ContactEmail);

/// <summary>A barrier report as the county's organisers see it.</summary>
public sealed record BarrierReportView(
    Guid Id, DateTimeOffset ReceivedAt, string? Page, string WhatHappened, string? AssistiveTech, string? ContactEmail, string Locale,
    string State, DateTimeOffset? ClosedAt, string? Outcome, string? Note)
{
    public bool IsOpen => State == "open";
}

/// <summary>
/// Barriers reported from the accessibility statement (D169). Anyone may report one, signed in or
/// not, and no account is recorded with it; the host limits how often an address may. The county's
/// organisers (<c>accessibility.respond</c>) read them, reply by email where an address was left,
/// and close each with what came of it. Closing forgets the address. Receiving and closing are
/// audited, never with what was written.
/// </summary>
public sealed partial class BarrierReports(PlatformDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock)
{
    public const string Received = "platform.accessibility_report.received";
    public const string Closed = "platform.accessibility_report.closed";

    public const int MaxWhat = 4000;
    public const int MaxPage = 500;
    public const int MaxTech = 200;
    public const int MaxNote = 2000;

    /// <summary>How many closed reports the queue shows under the open ones.</summary>
    public const int RecentClosed = 50;

    private const string Columns =
        """
        select id as "Id", received_at as "ReceivedAt", page as "Page", what_happened as "WhatHappened", assistive_tech as "AssistiveTech",
               contact_email as "ContactEmail", locale as "Locale", state as "State", closed_at as "ClosedAt", outcome as "Outcome", note as "Note"
          from platform.accessibility_report
        """;

    /// <summary>Files a report. <paramref name="locale"/> is the language the reader was using.</summary>
    public async Task<Result<Guid>> ReceiveAsync(BarrierInput input, string locale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        string? what = Text(input.WhatHappened);
        if (what is not { Length: >= 10 and <= MaxWhat })
        {
            return Result<Guid>.Failure(Error.Validation("accessibility.what", "Say what got in your way, in 10 to 4,000 characters."));
        }

        string? page = Text(input.Page);
        if (page is { Length: > MaxPage })
        {
            return Result<Guid>.Failure(Error.Validation("accessibility.page", "Say where it was in up to 500 characters."));
        }

        string? tech = Text(input.AssistiveTech);
        if (tech is { Length: > MaxTech })
        {
            return Result<Guid>.Failure(Error.Validation("accessibility.tech", "Say what you use in up to 200 characters."));
        }

        string? email = Text(input.ContactEmail);
        if (email is not null && (email.Length > 320 || !EmailShape().IsMatch(email)))
        {
            return Result<Guid>.Failure(Error.Validation("accessibility.contact", "An email address for a reply, if you'd like one, needs to be an email address."));
        }

        Guid id = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        DateTimeOffset now = clock.StoredNow();
        await db.InTransactionAsync(async ct =>
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 insert into platform.accessibility_report (id, tenant_id, received_at, page, what_happened, assistive_tech, contact_email, locale)
                 values ({id}, {tenantId}, {now}, {page}, {what}, {tech}, {email}, {locale})
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Received, id, null, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        return Result<Guid>.Success(id);
    }

    /// <summary>The open reports, oldest first, then the most recently closed.</summary>
    public Task<IReadOnlyList<BarrierReportView>> ListAsync(CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<BarrierReportView>>(async ct =>
        [
            .. await db.Database.SqlQueryRaw<BarrierReportView>(Columns + " where state = 'open' order by received_at, id").ToListAsync(ct).ConfigureAwait(false),
            .. await db.Database.SqlQueryRaw<BarrierReportView>(Columns + " where state = 'closed' order by closed_at desc, id limit {0}", RecentClosed)
                .ToListAsync(ct).ConfigureAwait(false),
        ], cancellationToken);

    /// <summary>
    /// Closes an open report with what came of it, and forgets the reply address: reply before
    /// closing.
    /// </summary>
    public async Task<Result> CloseAsync(Guid id, string? outcome, string? note, UserId actor, CancellationToken cancellationToken = default)
    {
        if (outcome is null || !BarrierOutcomes.All.Contains(outcome, StringComparer.Ordinal))
        {
            return Result.Failure(Error.Validation("accessibility.outcome", "Choose what came of it."));
        }

        string? said = Text(note);
        if (said is { Length: > MaxNote })
        {
            return Result.Failure(Error.Validation("accessibility.note", "A note of up to 2,000 characters."));
        }

        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        return await db.InTransactionAsync(async ct =>
        {
            int closed = await db.Database.ExecuteSqlAsync(
                $"""
                 update platform.accessibility_report
                    set state = 'closed', closed_at = {now}, closed_by = {by}, outcome = {outcome}, note = {said}, contact_email = null
                  where id = {id} and state = 'open'
                 """, ct).ConfigureAwait(false);
            if (closed == 0)
            {
                bool exists = await db.Database.SqlQuery<bool>($"select exists (select 1 from platform.accessibility_report where id = {id}) as \"Value\"")
                    .SingleAsync(ct).ConfigureAwait(false);
                return Result.Failure(exists
                    ? Error.Conflict("accessibility.closed", "That report was already closed.")
                    : Error.NotFound("accessibility.not_found", "There's no such report."));
            }

            await AuditAsync(Closed, id, actor, ct, ("outcome", outcome)).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task AuditAsync(string action, Guid id, UserId? actor, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            ActorId = actor,
            SubjectKind = "accessibility_report",
            SubjectIds = [id],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailShape();
}

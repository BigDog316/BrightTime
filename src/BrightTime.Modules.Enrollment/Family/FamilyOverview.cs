using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Enrollment.Persistence;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Privacy;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Enrollment.Family;

/// <summary>A program a young person is in, or waiting for (with their place in the line).</summary>
public sealed record CardProgram(Guid ListingId, string Title, int? Position = null);

/// <summary>The next time one of their programs meets.</summary>
public sealed record CardMeeting(Guid ListingId, string Title, DateTimeOffset StartsAt);

/// <summary>A deadline coming up on one of their programs or applications.</summary>
public sealed record CardDeadline(Guid ListingId, string Title, string Kind, DateTimeOffset DueAt, string? Label);

/// <summary>
/// Something the family has to do on an application: finish a draft (<c>draft</c>), answer an
/// offer (<c>offer</c>), sign waivers (<c>waivers</c>, with how many), or pay (<c>fee</c>, with the
/// default fee's amount). Each opens the application, where it's done.
/// </summary>
public sealed record CardAction(string Kind, Guid ApplicationId, Guid ListingId, string Title, int? Count = null, int? AmountCents = null);

/// <summary>One young person's card on the family dashboard (D148, plan/06).</summary>
[YouthData]
public sealed record MemberCard(
    Guid MemberId, string FirstName, IReadOnlyList<CardProgram> Enrolled, IReadOnlyList<CardProgram> Waiting, CardMeeting? Next,
    IReadOnlyList<CardDeadline> Deadlines, IReadOnlyList<CardAction> ToDo);

/// <summary>
/// The family dashboard (D148, plan/06's "one card per child"): for each young person in the
/// household, the programs they're in and waiting for, the next meeting, deadlines in the next
/// <see cref="DeadlineDays"/> days, and what the family has to do (drafts, offers, waivers, fees).
/// Only the household's owner sees it, and the read is audited, as reading the applications is.
/// </summary>
/// <remarks>
/// A fee is to pay when an offered or accepted application's program charges and no payment for
/// it has succeeded, is going through, or was waived. A fee charged again (weekly, say) shows
/// as paid once one payment has gone through; the application's own page has the detail.
/// </remarks>
public sealed class FamilyOverview(
    EnrollmentDbContext db, IFieldCipher cipher, ITenantContext tenant, AuditTrail audit, IClock clock,
    IListingDetails listings, IListingOccurrences occurrences, Waivers.Waivers waivers)
{
    public const string Read = "enrollment.family_overview.read";

    public const int DeadlineDays = 30;

    public const int MeetingDays = 60;

    private static readonly string[] Live = ["draft", "submitted", "under_review", "waitlisted", "offered", "accepted"];

    private static readonly HashSet<string> Settled = new(StringComparer.Ordinal) { "succeeded", "processing", "waived" };

    public async Task<IReadOnlyList<MemberCard>> CardsAsync(UserId owner, CancellationToken cancellationToken = default)
    {
        Guid me = owner.Value;
        var data = await db.InTransactionAsync(async ct =>
        {
            var members = await (from m in db.FamilyMembers.AsNoTracking()
                                 join p in db.FamilyProfiles on m.FamilyProfileId equals p.Id
                                 where p.OwnerUserId == me && (m.MemberRole == "youth" || m.MemberRole == "child")
                                 orderby m.CreatedAt
                                 select new { m.Id, m.FirstNameEnc }).ToListAsync(ct).ConfigureAwait(false);
            Guid[] ids = [.. members.Select(m => m.Id)];
            var enrolments = await db.Enrollments.AsNoTracking()
                .Where(e => ids.Contains(e.FamilyMemberId) && e.Status == "active")
                .Select(e => new { e.FamilyMemberId, e.ListingId, e.SeatKind, e.WaitlistPosition }).ToListAsync(ct).ConfigureAwait(false);
            var applications = await db.Applications.AsNoTracking()
                .Where(a => ids.Contains(a.FamilyMemberId) && Live.Contains(a.Status))
                .Select(a => new { a.Id, a.FamilyMemberId, a.ListingId, a.Status }).ToListAsync(ct).ConfigureAwait(false);
            Guid[] owing = [.. applications.Where(a => a.Status is "offered" or "accepted").Select(a => a.ListingId).Distinct()];
            var fees = await db.FeeSchedules.AsNoTracking().Where(f => owing.Contains(f.ListingId))
                .Select(f => new { f.ListingId, f.AmountCents, f.IsDefault }).ToListAsync(ct).ConfigureAwait(false);
            Guid[] applicationIds = [.. applications.Select(a => a.Id)];
            var paid = await db.PaymentIntents.AsNoTracking().Where(p => p.ApplicationId != null && applicationIds.Contains(p.ApplicationId.Value))
                .Select(p => new { ApplicationId = p.ApplicationId!.Value, p.Status }).ToListAsync(ct).ConfigureAwait(false);
            await audit.RecordInTransactionAsync(db, new AuditAccess { Action = Read, SubjectKind = "family_member", SubjectIds = ids }, ct).ConfigureAwait(false);

            return (members, enrolments, applications, fees, paid);
        }, cancellationToken).ConfigureAwait(false);

        // Titles, meetings and deadlines are Opportunities'; asked once per listing.
        Guid[] listingIds = [.. data.enrolments.Select(e => e.ListingId).Concat(data.applications.Select(a => a.ListingId)).Distinct()];
        Dictionary<Guid, string> titles = [];
        foreach (Guid id in listingIds)
        {
            titles[id] = (await listings.GetForReviewAsync(tenant.TenantId, id, tenant.Locale.Code, cancellationToken).ConfigureAwait(false))?.Title ?? "";
        }

        DateTimeOffset now = clock.UtcNow;
        Dictionary<Guid, ListingTime?> nextOf = [];
        foreach (Guid id in data.enrolments.Where(e => e.SeatKind == "enrolled").Select(e => e.ListingId).Distinct())
        {
            IReadOnlyList<ListingTime> times = await occurrences.GetAsync(id, now, now.AddDays(MeetingDays), cancellationToken).ConfigureAwait(false);
            nextOf[id] = times.Count > 0 ? times[0] : null;
        }

        IReadOnlyList<ListingDeadlineDue> deadlines = listingIds.Length == 0 ? [] : await occurrences.DeadlinesAsync(listingIds, now, now.AddDays(DeadlineDays), cancellationToken).ConfigureAwait(false);

        List<MemberCard> cards = [];
        foreach (var member in data.members)
        {
            var mine = data.enrolments.Where(e => e.FamilyMemberId == member.Id).ToList();
            List<CardProgram> enrolled = [.. mine.Where(e => e.SeatKind == "enrolled").Select(e => new CardProgram(e.ListingId, titles[e.ListingId])).OrderBy(p => p.Title, StringComparer.CurrentCulture)];
            List<CardProgram> waiting = [.. mine.Where(e => e.SeatKind == "waitlist").Select(e => new CardProgram(e.ListingId, titles[e.ListingId], e.WaitlistPosition)).OrderBy(p => p.Position)];
            CardMeeting? next = enrolled
                .Select(p => nextOf.GetValueOrDefault(p.ListingId) is { } t ? new CardMeeting(p.ListingId, p.Title, t.StartsAt) : null)
                .OfType<CardMeeting>().OrderBy(m => m.StartsAt).FirstOrDefault();

            var theirs = data.applications.Where(a => a.FamilyMemberId == member.Id).ToList();
            HashSet<Guid> theirListings = [.. mine.Select(e => e.ListingId), .. theirs.Select(a => a.ListingId)];
            List<CardDeadline> due = [.. deadlines.Where(d => theirListings.Contains(d.ListingId))
                .Select(d => new CardDeadline(d.ListingId, titles.GetValueOrDefault(d.ListingId, ""), d.Kind, d.DueAt, d.Label)).OrderBy(d => d.DueAt)];

            List<CardAction> todo = [];
            foreach (var a in theirs)
            {
                string title = titles.GetValueOrDefault(a.ListingId, "");
                switch (a.Status)
                {
                    case "draft":
                        todo.Add(new CardAction("draft", a.Id, a.ListingId, title));
                        break;
                    case "offered":
                        todo.Add(new CardAction("offer", a.Id, a.ListingId, title));
                        break;
                }

                if (a.Status is "offered" or "accepted")
                {
                    // Waivers reads in its caller's transaction, on the same scoped context.
                    Guid listing = a.ListingId;
                    Guid memberId = member.Id;
                    int unsigned = (await db.InTransactionAsync(ct => waivers.UnsignedAsync(listing, memberId, ct), cancellationToken).ConfigureAwait(false)).Count;
                    if (unsigned > 0)
                    {
                        todo.Add(new CardAction("waivers", a.Id, a.ListingId, title, Count: unsigned));
                    }

                    var fee = data.fees.Where(f => f.ListingId == a.ListingId).OrderByDescending(f => f.IsDefault).FirstOrDefault();
                    if (fee is not null && !data.paid.Any(p => p.ApplicationId == a.Id && Settled.Contains(p.Status)))
                    {
                        todo.Add(new CardAction("fee", a.Id, a.ListingId, title, AmountCents: fee.AmountCents));
                    }
                }
            }

            string name = await cipher.DecryptAsync(tenant.TenantId, member.FirstNameEnc, cancellationToken).ConfigureAwait(false) ?? "";
            cards.Add(new MemberCard(member.Id, name, enrolled, waiting, next, due, todo));
        }

        return cards;
    }
}

using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Landscape.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Landscape.Retention;

/// <summary>
/// Survey responses past the tenant's <c>survey_response</c> period (D180), a survey at a time: all
/// of a survey's responses go together once it's over and its newest response was started or
/// submitted before the period began, so its results are all there or not at all.
/// </summary>
/// <remarks>
/// Over is what <c>landscape.submit_survey_response</c> refuses: not open, or open with its window
/// closed. The survey is locked while its responses go, so it can't be reopened in between. Their
/// answers and reported barriers go with them (on delete cascade), so the county's need maps cover
/// the period at most. The survey and its questions stay, with no responses.
/// </remarks>
public sealed class SurveyResponsePruner(LandscapeDbContext db) : IRetentionPruner
{
    public string DataClass => Infrastructure.Retention.DataClass.SurveyResponse;

    public async Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        long total = 0;
        int surveys;
        do
        {
            (int found, int responses) = await db.InTransactionAsync(async ct =>
            {
                List<Guid> ids = await db.Database.SqlQuery<Guid>(
                    $"""
                     select s.id as "Value" from landscape.survey s
                      where not (s.status = 'open' and (s.closes_at is null or s.closes_at > now()))
                        and exists (select 1 from landscape.survey_response r where r.survey_id = s.id)
                        and not exists (select 1 from landscape.survey_response r
                                         where r.survey_id = s.id and greatest(r.started_at, r.submitted_at) >= {before})
                      order by s.created_at
                      limit {RetentionBatches.Size}
                      for update of s skip locked
                     """).ToListAsync(ct).ConfigureAwait(false);
                if (ids.Count == 0)
                {
                    return (0, 0);
                }

                Guid[] gone = [.. ids];
                // Answers and reported barriers go with their response (on delete cascade).
                int deleted = await db.Database.ExecuteSqlAsync(
                    $"delete from landscape.survey_response where survey_id = any({gone})", ct).ConfigureAwait(false);
                return (ids.Count, deleted);
            }, cancellationToken).ConfigureAwait(false);

            surveys = found;
            total += responses;
        }
        while (surveys >= RetentionBatches.Size);

        return total;
    }
}

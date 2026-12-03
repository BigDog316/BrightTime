using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Learning.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Learning.Privacy;

/// <summary>
/// A young person's record in their copy (D163): their portfolio settings, what they took part in,
/// skills, goals, projects with their pictures, badges (with the signed credentials), playlists and
/// each step's progress, and the portfolio files they made. Pictures go in <c>pictures/</c>, up to
/// <see cref="MaxPictureBytes"/> in all.
/// </summary>
public sealed class LearningSubjectData(LearningDbContext db, IFieldCipher cipher, ITenantContext tenant, IMediaLibrary media) : ISubjectData
{
    public const long MaxPictureBytes = 100L * 1024 * 1024;

    public string Name => "learning";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "learning.badge_assertion.recipient_user_id",
        "learning.learner_goal.user_id",
        "learning.learner_profile.user_id",
        "learning.learner_skill.user_id",
        "learning.participation_record.user_id",
        "learning.playlist_enrollment.user_id",
        "learning.portfolio_export.user_id",
        "learning.project.user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["learning.badge_assertion.awarded_by"] = LeftOutBecause.StaffWork,
        ["learning.learner_skill.asserted_by"] = LeftOutBecause.StaffWork,
        ["learning.participation_record.verified_by"] = LeftOutBecause.StaffWork,
        ["learning.playlist.created_by"] = LeftOutBecause.StaffWork,
        ["learning.playlist_step_progress.reviewed_by"] = LeftOutBecause.StaffWork,
        ["learning.project.approved_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(person.Value);
        JsonObject records = new()
        {
            ["portfolio"] = await rows.ReadAsync(
                "select to_jsonb(l) from learning.learner_profile l where l.user_id = @person", p, cancellationToken).ConfigureAwait(false),
            ["took_part_in"] = await rows.ReadAsync(
                "select to_jsonb(r) from learning.participation_record r where r.user_id = @person order by r.started_on", p, cancellationToken).ConfigureAwait(false),
            ["skills"] = await rows.ReadAsync(
                "select to_jsonb(s) from learning.learner_skill s where s.user_id = @person order by s.asserted_at", p, cancellationToken).ConfigureAwait(false),
            ["goals"] = await rows.ReadAsync(
                "select to_jsonb(g) from learning.learner_goal g where g.user_id = @person order by g.created_at", p, cancellationToken).ConfigureAwait(false),
            ["projects"] = await rows.ReadAsync(
                """
                select to_jsonb(pr) || jsonb_build_object('pictures',
                         (select coalesce(jsonb_agg(jsonb_build_object('file', 'pictures/' || pm.media_id, 'caption', pm.caption, 'alt_text', pm.alt_text)
                                                    order by pm.sort_order), '[]'::jsonb)
                            from learning.project_media pm where pm.project_id = pr.id))
                  from learning.project pr where pr.user_id = @person order by pr.created_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["badges"] = await rows.ReadAsync(
                "select to_jsonb(b) from learning.badge_assertion b where b.recipient_user_id = @person order by b.issued_on", p, cancellationToken).ConfigureAwait(false),
            ["playlists"] = await rows.ReadAsync(
                "select to_jsonb(e) from learning.playlist_enrollment e where e.user_id = @person order by e.started_at", p, cancellationToken).ConfigureAwait(false),
            ["playlist_steps"] = await rows.ReadAsync(
                """
                select to_jsonb(s) || jsonb_build_object('playlist_id', e.playlist_id)
                  from learning.playlist_step_progress s join learning.playlist_enrollment e on e.id = s.playlist_enrollment_id
                 where e.user_id = @person order by e.started_at, s.completed_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["portfolio_files_made"] = await rows.ReadAsync(
                "select to_jsonb(x) from learning.portfolio_export x where x.user_id = @person order by x.requested_at", p, cancellationToken).ConfigureAwait(false),
        };

        Guid id = person.Value;
        List<Guid> pictures = await db.InTransactionAsync(ct => db.Database.SqlQuery<Guid>(
                $"""
                 select pm.media_id as "Value" from learning.project_media pm join learning.project pr on pr.id = pm.project_id where pr.user_id = {id}
                 union
                 select l.avatar_media_id from learning.learner_profile l where l.user_id = {id} and l.avatar_media_id is not null
                 """).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        List<SubjectFile> files = [];
        List<string> notes = [];
        long total = 0;
        foreach (Guid picture in pictures.Order())
        {
            if (await media.GetAsync(picture, cancellationToken).ConfigureAwait(false) is not { } file)
            {
                continue;
            }

            if (total + file.Bytes.Length > MaxPictureBytes)
            {
                notes.Add($"Some pictures were left out to keep this copy under {MaxPictureBytes / (1024 * 1024)} MB; they're still on your projects.");
                break;
            }

            total += file.Bytes.Length;
            files.Add(new SubjectFile($"pictures/{picture}{Extension(file.ContentType)}", file.Bytes));
        }

        return new SubjectSection(Name, records) { Files = files, Notes = notes };
    }

    private static string Extension(string contentType) => contentType switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        _ => "",
    };
}

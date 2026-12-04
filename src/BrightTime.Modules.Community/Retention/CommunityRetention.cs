using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Community.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Community.Retention;

/// <summary>
/// A group's posts past the tenant's <c>community_post</c> period (D177), a thread at a time: a
/// post and its replies go together once the newest of them was written, published or edited
/// before the period began.
/// </summary>
/// <remarks>
/// A thread any open, triaged or escalated report is about is kept until every such report is
/// closed. The posts' screening results go with them, and so do their pictures unless something
/// else uses them. Reports and moderation actions about them stay, as the moderation record.
/// </remarks>
public sealed class PostPruner(CommunityDbContext db, IMediaLibrary media) : IRetentionPruner
{
    public string DataClass => Infrastructure.Retention.DataClass.CommunityPost;

    public async Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        long total = 0;
        int threads;
        do
        {
            (int roots, int posts, List<Guid> pictures) = await db.InTransactionAsync(async ct =>
            {
                List<Guid> roots = await db.Database.SqlQuery<Guid>(
                    $"""
                     select p.id as "Value" from community.post p
                      where p.reply_to_id is null
                        and greatest(p.created_at, p.published_at, p.edited_at) < {before}
                        and not exists (select 1 from community.post r
                                         where r.reply_to_id = p.id and greatest(r.created_at, r.published_at, r.edited_at) >= {before})
                        and not exists (select 1 from community.report x
                                         where x.state in ('open', 'triaged', 'escalated') and x.target_kind = 'post'
                                           and (x.target_id = p.id
                                                or x.target_id in (select r.id from community.post r where r.reply_to_id = p.id)))
                      order by p.created_at
                      limit {RetentionBatches.Size}
                      for update of p skip locked
                     """).ToListAsync(ct).ConfigureAwait(false);
                if (roots.Count == 0)
                {
                    return (0, 0, new List<Guid>());
                }

                Guid[] rootIds = [.. roots];
                List<Guid> thread = await db.Database.SqlQuery<Guid>(
                    $"select id as \"Value\" from community.post where id = any({rootIds}) or reply_to_id = any({rootIds})")
                    .ToListAsync(ct).ConfigureAwait(false);
                Guid[] threadIds = [.. thread];
                List<Guid> pictures = await db.Database.SqlQuery<Guid>(
                    $"select distinct media_id as \"Value\" from community.post_media where post_id = any({threadIds})")
                    .ToListAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync(
                    $"delete from community.screening_result where target_kind = 'post' and target_id = any({threadIds})", ct).ConfigureAwait(false);
                // Replies and the pictures' links go with their post (on delete cascade).
                await db.Database.ExecuteSqlAsync($"delete from community.post where id = any({rootIds})", ct).ConfigureAwait(false);
                return (roots.Count, thread.Count, pictures);
            }, cancellationToken).ConfigureAwait(false);

            threads = roots;
            total += posts;
            await CommunityRetention.RemovePicturesAsync(media, pictures, cancellationToken).ConfigureAwait(false);
        }
        while (threads >= RetentionBatches.Size);

        return total;
    }
}

/// <summary>
/// Conversations past the tenant's <c>message</c> period (D177), whole: a conversation goes, with
/// its messages and participants, once its last message was sent or edited before the period
/// began (or, with none, once it was started before then).
/// </summary>
/// <remarks>
/// A conversation any open, triaged or escalated report about one of its messages is kept until
/// every such report is closed. The messages' screening results go with them, and their pictures
/// unless something else uses them. A mute that names a message as its cause keeps the mute and
/// loses the link; reports and moderation actions stay.
/// </remarks>
public sealed class MessagePruner(CommunityDbContext db, IMediaLibrary media) : IRetentionPruner
{
    public string DataClass => Infrastructure.Retention.DataClass.Message;

    public async Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        long total = 0;
        int conversations;
        do
        {
            (int gone, int messages, List<Guid> pictures) = await db.InTransactionAsync(async ct =>
            {
                List<Guid> ids = await db.Database.SqlQuery<Guid>(
                    $"""
                     select c.id as "Value" from community.conversation c
                      where c.created_at < {before}
                        and not exists (select 1 from community.message m
                                         where m.conversation_id = c.id and greatest(m.sent_at, m.edited_at) >= {before})
                        and not exists (select 1 from community.report x
                                          join community.message m on m.id = x.target_id and m.conversation_id = c.id
                                         where x.state in ('open', 'triaged', 'escalated') and x.target_kind = 'message')
                      order by c.created_at
                      limit {RetentionBatches.Size}
                      for update of c skip locked
                     """).ToListAsync(ct).ConfigureAwait(false);
                if (ids.Count == 0)
                {
                    return (0, 0, new List<Guid>());
                }

                Guid[] conversationIds = [.. ids];
                List<Guid> messageIds = await db.Database.SqlQuery<Guid>(
                    $"select id as \"Value\" from community.message where conversation_id = any({conversationIds})")
                    .ToListAsync(ct).ConfigureAwait(false);
                Guid[] gone = [.. messageIds];
                List<Guid> pictures = await db.Database.SqlQuery<Guid>(
                    $"select distinct media_id as \"Value\" from community.message_media where message_id = any({gone})")
                    .ToListAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync(
                    $"delete from community.screening_result where target_kind = 'message' and target_id = any({gone})", ct).ConfigureAwait(false);
                // Messages, participants and the pictures' links go with their conversation (on delete cascade).
                await db.Database.ExecuteSqlAsync($"delete from community.conversation where id = any({conversationIds})", ct).ConfigureAwait(false);
                return (ids.Count, messageIds.Count, pictures);
            }, cancellationToken).ConfigureAwait(false);

            conversations = gone;
            total += messages;
            await CommunityRetention.RemovePicturesAsync(media, pictures, cancellationToken).ConfigureAwait(false);
        }
        while (conversations >= RetentionBatches.Size);

        return total;
    }
}

internal static class CommunityRetention
{
    /// <summary>Each picture that nothing else uses, removed with its bytes and audited by the library.</summary>
    public static async Task RemovePicturesAsync(IMediaLibrary media, IReadOnlyList<Guid> pictures, CancellationToken ct)
    {
        foreach (Guid picture in pictures)
        {
            await media.RemoveIfUnusedAsync(picture, UserId.None, ct).ConfigureAwait(false);
        }
    }
}

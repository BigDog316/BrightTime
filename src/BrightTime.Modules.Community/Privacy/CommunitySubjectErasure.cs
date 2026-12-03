using BrightTime.Infrastructure.Privacy;
using BrightTime.Modules.Community.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Community.Privacy;

/// <summary>
/// A person's community once they're deleted (D164). Their groups, challenge work (with its
/// feedback) and showcase items go. Their posts become "deleted by its author", empty, so replies
/// others wrote stay; their pictures go. A post a moderator took down stays as it was, as the
/// moderation record. What they wrote in a conversation stays for those in it,
/// and they're shown as having left it. Reports they made stay, unlinked; mutes and suspensions
/// stay as the moderation record.
/// </summary>
/// <remarks>
/// It waits (<see cref="ErasureHolds.Safety"/>) while they're muted or suspended, while something
/// of theirs waits for a moderator, and while a report about them or what they wrote is open:
/// deleting them then would take away what keeps someone safe.
/// </remarks>
public sealed class CommunitySubjectErasure(CommunityDbContext db, IMediaLibrary media) : ISubjectErasure
{
    public string Name => "community";

    public IReadOnlyDictionary<string, string> Columns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["community.showcase_item.author_user_id"] = Erased.Deleted,
        ["community.space_member.user_id"] = Erased.Deleted,
        ["community.submission.author_user_id"] = Erased.Deleted,
        ["community.conversation_participant.user_id"] = Erased.Cleared,
        ["community.post.author_user_id"] = Erased.Cleared,
        ["community.report.reporter_user_id"] = Erased.Unlinked,
        ["community.rubric.created_by"] = Erased.Unlinked,
        ["community.showcase_item.unpublished_by"] = Erased.Unlinked,
        ["community.message.sender_user_id"] = Erased.Record,
        ["community.person_restriction.user_id"] = Erased.Holds,
        ["community.challenge.created_by"] = Erased.StaffWork,
        ["community.conversation.created_by"] = Erased.StaffWork,
        ["community.feedback.mentor_user_id"] = Erased.StaffWork,
        ["community.message.removed_by"] = Erased.StaffWork,
        ["community.moderation_action.actor_user_id"] = Erased.StaffWork,
        ["community.person_restriction.imposed_by"] = Erased.StaffWork,
        ["community.person_restriction.lifted_by"] = Erased.StaffWork,
        ["community.post.removed_by"] = Erased.StaffWork,
        ["community.report.assigned_to"] = Erased.StaffWork,
        ["community.showcase_item.approved_by"] = Erased.StaffWork,
        ["community.space.created_by"] = Erased.StaffWork,
    };

    public async Task<IReadOnlyList<string>> HoldsAsync(UserId person, CancellationToken cancellationToken = default) =>
        await ErasureSql.AnyAsync(db, person,
            """
            select exists (select 1 from community.person_restriction r
                            where r.user_id = @person and r.lifted_at is null and coalesce(r.ends_at, 'infinity') > now())
                or exists (select 1 from community.message m where m.sender_user_id = @person and m.state in ('screening','held'))
                or exists (select 1 from community.post p where p.author_user_id = @person and p.state in ('screening','held'))
                or exists (select 1 from community.report r
                            where r.state in ('open','triaged','escalated')
                              and ((r.target_kind in ('user','portfolio') and r.target_id = @person)
                                or (r.target_kind = 'message' and exists (select 1 from community.message m where m.id = r.target_id and m.sender_user_id = @person))
                                or (r.target_kind = 'post' and exists (select 1 from community.post p where p.id = r.target_id and p.author_user_id = @person))
                                or (r.target_kind = 'submission' and exists (select 1 from community.submission s where s.id = r.target_id and s.author_user_id = @person))
                                or (r.target_kind = 'showcase_item' and exists (select 1 from community.showcase_item i where i.id = r.target_id and i.author_user_id = @person))))
              as "Value"
            """, cancellationToken).ConfigureAwait(false)
            ? [ErasureHolds.Safety]
            : [];

    public async Task<int> EraseAsync(UserId person, CancellationToken cancellationToken = default)
    {
        List<Guid> pictures = await ErasureSql.IdsAsync(db, person,
            """
            select m.media_id as "Value" from community.post_media m join community.post p on p.id = m.post_id
             where p.author_user_id = @person and p.state <> 'removed'
            """, cancellationToken).ConfigureAwait(false);
        int changed = await ErasureSql.RunAsync(db, person,
        [
            "update community.report set reporter_user_id = null where reporter_user_id = @person",
            "update community.rubric set created_by = null where created_by = @person",
            "update community.showcase_item set unpublished_by = null where unpublished_by = @person",
            "delete from community.showcase_item where author_user_id = @person",
            "delete from community.submission where author_user_id = @person",
            "delete from community.space_member where user_id = @person",
            "delete from community.post_media m using community.post p where p.id = m.post_id and p.author_user_id = @person and p.state <> 'removed'",
            """
            update community.post set state = 'deleted_by_author', body = null, published_at = null, held_reason = null,
                                      screen_result = null, edited_at = null
             where author_user_id = @person and (state = 'published' or (state = 'deleted_by_author' and body is not null))
            """,
            """
            update community.conversation_participant set removed_at = coalesce(removed_at, now()), last_read_at = null
             where user_id = @person and (removed_at is null or last_read_at is not null)
            """,
        ], cancellationToken).ConfigureAwait(false);
        foreach (Guid picture in pictures)
        {
            await media.RemoveIfUnusedAsync(picture, person, cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }
}

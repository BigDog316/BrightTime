using System.Text.Json.Nodes;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Privacy;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Community.Persistence;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Modules.Community.Privacy;

/// <summary>
/// A person's conversations and community in their copy (D163): the conversations they're in, what
/// they wrote and what adults wrote to them there (never another young person's words, nor a message
/// held or removed before it reached them), their posts and groups, challenge work with the
/// feedback on it, showcase items, the reports they made, and any mute or suspension.
/// </summary>
public sealed class CommunitySubjectData(CommunityDbContext db, IFieldCipher cipher, ITenantContext tenant) : ISubjectData
{
    public string Name => "community";

    public IReadOnlyCollection<string> Covers { get; } =
    [
        "community.conversation_participant.user_id",
        "community.message.sender_user_id",
        "community.person_restriction.user_id",
        "community.post.author_user_id",
        "community.report.reporter_user_id",
        "community.showcase_item.author_user_id",
        "community.space_member.user_id",
        "community.submission.author_user_id",
    ];

    public IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["community.challenge.created_by"] = LeftOutBecause.StaffWork,
        ["community.conversation.created_by"] = LeftOutBecause.StaffWork,
        ["community.feedback.mentor_user_id"] = LeftOutBecause.StaffWork,
        ["community.message.removed_by"] = LeftOutBecause.StaffWork,
        ["community.moderation_action.actor_user_id"] = LeftOutBecause.StaffWork,
        ["community.person_restriction.imposed_by"] = LeftOutBecause.StaffWork,
        ["community.person_restriction.lifted_by"] = LeftOutBecause.StaffWork,
        ["community.post.removed_by"] = LeftOutBecause.StaffWork,
        ["community.report.assigned_to"] = LeftOutBecause.StaffWork,
        ["community.rubric.created_by"] = LeftOutBecause.StaffWork,
        ["community.showcase_item.approved_by"] = LeftOutBecause.StaffWork,
        ["community.showcase_item.unpublished_by"] = LeftOutBecause.StaffWork,
        ["community.space.created_by"] = LeftOutBecause.StaffWork,
    };

    public async Task<SubjectSection> CollectAsync(UserId person, CancellationToken cancellationToken = default)
    {
        SubjectRows rows = new(db, cipher, tenant.TenantId);
        SubjectParameters p = new(person.Value);
        return new SubjectSection(Name, new JsonObject
        {
            ["conversations"] = await rows.ReadAsync(
                """
                select to_jsonb(c) || jsonb_build_object('your_part', me.participant_role, 'joined_at', me.added_at, 'left_at', me.removed_at)
                  from community.conversation c
                  join community.conversation_participant me on me.conversation_id = c.id and me.user_id = @person
                 order by c.created_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["messages"] = await rows.ReadAsync(
                """
                select to_jsonb(m) || jsonb_build_object('from_you', m.sender_user_id = @person)
                  from community.message m
                  join community.conversation_participant me on me.conversation_id = m.conversation_id and me.user_id = @person
                 where m.sender_user_id = @person
                    or (m.state = 'sent'
                        and exists (select 1 from community.conversation_participant s
                                     where s.conversation_id = m.conversation_id and s.user_id = m.sender_user_id and not s.is_minor))
                 order by m.sent_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["groups"] = await rows.ReadAsync(
                "select to_jsonb(s) from community.space_member s where s.user_id = @person order by s.joined_at", p, cancellationToken).ConfigureAwait(false),
            ["posts"] = await rows.ReadAsync(
                "select to_jsonb(t) from community.post t where t.author_user_id = @person order by t.created_at", p, cancellationToken).ConfigureAwait(false),
            ["challenge_work"] = await rows.ReadAsync(
                "select to_jsonb(s) from community.submission s where s.author_user_id = @person order by s.created_at", p, cancellationToken).ConfigureAwait(false),
            ["feedback_on_your_work"] = await rows.ReadAsync(
                """
                select to_jsonb(f) from community.feedback f join community.submission s on s.id = f.submission_id
                 where s.author_user_id = @person order by f.created_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["showcase"] = await rows.ReadAsync(
                "select to_jsonb(i) from community.showcase_item i where i.author_user_id = @person order by i.published_at", p, cancellationToken).ConfigureAwait(false),
            ["reports_you_made"] = await rows.ReadAsync(
                // What they said and where it stands; not the moderators' notes, which are about someone else.
                """
                select jsonb_build_object('id', r.id, 'what', r.target_kind, 'reason', r.reason_code, 'details', r.details, 'state', r.state,
                                          'made_at', r.created_at, 'acknowledged_at', r.acknowledged_at, 'resolved_at', r.resolved_at)
                  from community.report r where r.reporter_user_id = @person order by r.created_at
                """, p, cancellationToken).ConfigureAwait(false),
            ["mutes_and_suspensions"] = await rows.ReadAsync(
                "select to_jsonb(r) from community.person_restriction r where r.user_id = @person order by r.starts_at", p, cancellationToken).ConfigureAwait(false),
        });
    }
}

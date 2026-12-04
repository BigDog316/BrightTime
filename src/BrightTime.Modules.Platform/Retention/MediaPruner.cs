using System.Globalization;
using BrightTime.Abstractions.Storage;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Retention;
using BrightTime.Modules.Platform.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BrightTime.Modules.Platform.Retention;

/// <summary>
/// Media past the tenant's <c>media</c> period after nothing pointed at it any more (D181): each
/// night it stamps <c>unowned_since</c> on the tenant's media nothing points at, clears the stamp on
/// any that something points at again, and deletes, with its bytes and its smaller copies', what
/// was stamped before the period began.
/// </summary>
/// <remarks>
/// <para>
/// What points at media is read from the catalogue each run: every foreign key to
/// <c>platform.media_object</c>, whatever module it's in, but its own smaller copies
/// (<c>media_variant</c>), which go with it. So a column a module adds later is an owner without a
/// change here, and the delete is still refused by the key if something the check missed points at
/// it.
/// </para>
/// <para>
/// Media an owner's own pruner removes (a post's or a message's pictures, D177) never waits here.
/// Each stamp, clear and delete is a batch of 5,000 in its own transaction, the rows taken
/// <c>skip locked</c>; what's deleted is audited <c>media.removed</c> a batch at a time, with the
/// job as the actor.
/// </para>
/// </remarks>
public sealed class MediaPruner(PlatformDbContext db, IObjectStore store, IAuditWriter audit) : IRetentionPruner
{
    public const string RemovedAction = "media.removed";

    public string DataClass => Infrastructure.Retention.DataClass.Media;

    public async Task<long> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        List<string> owners = await OwnersAsync(cancellationToken).ConfigureAwait(false);
        // Each is an index lookup (every owning column has one); written as ands of not exists,
        // "unowned" is also an anti-join the planner can hash.
        string owned = string.Join(" or ", owners);
        string unowned = string.Join(" and ", owners.Select(o => "not " + o));
        string batch = string.Create(CultureInfo.InvariantCulture, $"limit {RetentionBatches.Size} for update of m skip locked");

        // Something points at it again: no longer waiting to go.
        await RepeatAsync(
            "update platform.media_object set unowned_since = null where id in (select m.id from platform.media_object m "
            + "where m.unowned_since is not null and (" + owned + ") " + batch + ")",
            cancellationToken).ConfigureAwait(false);

        // Nothing points at it: from tonight.
        await RepeatAsync(
            "update platform.media_object set unowned_since = now() where id in (select m.id from platform.media_object m "
            + "where m.unowned_since is null and " + unowned + " " + batch + ")",
            cancellationToken).ConfigureAwait(false);

        string due = "select m.id as \"Id\", m.object_key as \"ObjectKey\" from platform.media_object m "
            + "where m.unowned_since < {0} and " + unowned + " order by m.unowned_since " + batch;
        long total = 0;
        int found;
        do
        {
            found = await db.InTransactionAsync(async ct =>
            {
                List<Due> gone = await db.Database.SqlQueryRaw<Due>(due, before).ToListAsync(ct).ConfigureAwait(false);
                if (gone.Count == 0)
                {
                    return 0;
                }

                Guid[] ids = [.. gone.Select(g => g.Id)];
                List<string> copies = await db.MediaVariants.Where(v => ids.Contains(v.MediaId)).Select(v => v.ObjectKey)
                    .ToListAsync(ct).ConfigureAwait(false);
                // The copies' rows go with it (on delete cascade); the bytes are blobs of their own.
                await db.Database.ExecuteSqlAsync($"delete from platform.media_object where id = any({ids})", ct).ConfigureAwait(false);
                foreach (string key in gone.Select(g => g.ObjectKey).Concat(copies))
                {
                    await store.DeleteAsync(key, ct).ConfigureAwait(false);
                }

                await audit.RecordInTransactionAsync(db, new AuditAccess
                {
                    Action = RemovedAction,
                    SubjectKind = "media",
                    SubjectIds = ids,
                }, ct).ConfigureAwait(false);
                return gone.Count;
            }, cancellationToken).ConfigureAwait(false);
            total += found;
        }
        while (found >= RetentionBatches.Size);

        return total;
    }

    private async Task RepeatAsync(string update, CancellationToken cancellationToken)
    {
        int changed;
        do
        {
            changed = await db.InTransactionAsync(
                ct => db.Database.ExecuteSqlRawAsync(update, ct), cancellationToken).ConfigureAwait(false);
        }
        while (changed >= RetentionBatches.Size);
    }

    /// <summary>
    /// One <c>exists</c> for each column with a foreign key to <c>platform.media_object</c>, read
    /// from the catalogue: true of <c>m</c> when that column points at it.
    /// </summary>
    private async Task<List<string>> OwnersAsync(CancellationToken cancellationToken)
    {
        List<Owner> owners = await db.InTransactionAsync(ct => db.Database.SqlQuery<Owner>(
            $"""
             select n.nspname as "Schema", c.relname as "Table", a.attname as "Column"
               from pg_catalog.pg_constraint k
               join pg_catalog.pg_class c on c.oid = k.conrelid
               join pg_catalog.pg_namespace n on n.oid = c.relnamespace
               cross join lateral unnest(k.conkey, k.confkey) as u(col, ref)
               join pg_catalog.pg_attribute a on a.attrelid = k.conrelid and a.attnum = u.col
               join pg_catalog.pg_attribute r on r.attrelid = k.confrelid and r.attnum = u.ref
              where k.contype = 'f'
                and k.confrelid = 'platform.media_object'::regclass
                and k.conrelid <> 'platform.media_variant'::regclass
                and r.attname = 'id'
                and not c.relispartition
              order by 1, 2, 3
             """).ToListAsync(ct), cancellationToken).ConfigureAwait(false);
        if (owners.Count == 0)
        {
            throw new InvalidOperationException("Nothing in the catalogue points at platform.media_object, so every picture would look unowned.");
        }

        return [.. owners.Select(o => "exists (select 1 from " + Quote(o.Schema) + "." + Quote(o.Table) + " o where o." + Quote(o.Column) + " = m.id)")];
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private sealed record Owner(string Schema, string Table, string Column);

    private sealed record Due(Guid Id, string ObjectKey);
}

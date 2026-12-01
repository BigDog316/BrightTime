using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// M7's acceptance test (plan/09): <c>brighttime_readonly</c>, the research and civic role, has no
/// grant on any fact table. It may read the suppressed analytics views and the four reference
/// tables of places and categories, and nothing else, in any module schema, for any privilege.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class ReadonlyRoleTests(DatabaseFixture database)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Everything the role may do, as schema.relation:privilege.</summary>
    private static readonly string[] Allowed =
    [
        "analytics.v_demand_gap:SELECT",
        "analytics.v_participation_by_neighbourhood:SELECT",
        "platform.neighbourhood:SELECT",
        "platform.neighbourhood_name:SELECT",
        "platform.taxonomy_term:SELECT",
        "platform.taxonomy_term_name:SELECT",
    ];

    [Fact]
    public async Task The_readonly_role_reaches_only_suppressed_views_and_reference_tables()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");

        await using NpgsqlConnection connection = await Sql.OpenAsync(database.ConnectionString, Ct);
        await using NpgsqlCommand command = new(
            """
            select n.nspname || '.' || c.relname || ':' || p.privilege_type
              from pg_class c
              join pg_namespace n on n.oid = c.relnamespace
             cross join (values ('SELECT'), ('INSERT'), ('UPDATE'), ('DELETE'), ('TRUNCATE'), ('REFERENCES'), ('TRIGGER')) as p(privilege_type)
             where c.relkind in ('r', 'p', 'v', 'm', 'f')
               and n.nspname in ('platform','identity','directory','opportunity','enrollment','attendance','learning',
                                 'community','workforce','landscape','analytics','notify','integration','audit')
               and has_table_privilege('brighttime_readonly', c.oid, p.privilege_type)
             order by 1
            """, connection);
        List<string> granted = [];
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                granted.Add(reader.GetString(0));
            }
        }

        granted.ShouldBe(Allowed);
    }
}

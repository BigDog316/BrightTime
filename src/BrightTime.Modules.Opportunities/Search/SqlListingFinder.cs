using System.Data;
using System.Globalization;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Opportunities.Contracts;
using BrightTime.SharedKernel.Geo;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Paging;
using BrightTime.SharedKernel.Time;
using Npgsql;

namespace BrightTime.Modules.Opportunities.Search;

/// <summary>
/// The production finder: runs <see cref="SearchQueryBuilder"/>'s statement against
/// <c>opportunity.listing_search</c>.
/// </summary>
/// <remarks>
/// <para>
/// Decision D13. The query runs as <c>brighttime_finder</c>, a role that bypasses
/// row-level security and may read this one table and nothing else. Under the tenant
/// policy the planner could not use the search indexes; measured at 50,000 rows the
/// difference was 12–65 ms against 0.1–0.2 ms.
/// </para>
/// <para>
/// A text search first asks whether its words, as written, match anything with its filters
/// (<see cref="SearchQueryBuilder.BuildWordProbe"/>), in the same transaction (D113). When they
/// don't, its words are corrected against the catalogue's (<see cref="SearchQueryBuilder.BuildCorrection"/>)
/// and the corrected words are searched instead, said on the page (D197).
/// </para>
/// <para>
/// Isolation on this path therefore rests on the tenant predicate the builder always
/// emits. Two guards back it: this class refuses an empty tenant before connecting,
/// and the migration fails if <c>brighttime_finder</c> ever gains a privilege on any
/// other table. The role is entered with <c>SET LOCAL ROLE</c>, so the bypass lasts
/// for this transaction only and never for the connection.
/// </para>
/// </remarks>
public sealed class SqlListingFinder(NpgsqlDataSource dataSource, IClock clock) : IListingFinder
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "The statement is composed by SearchQueryBuilder from fixed fragments only; every " +
                        "caller value is bound as a parameter. SearchQueryBuilderTests asserts that hostile " +
                        "input never reaches the statement text.")]
    public async Task<FinderPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.TenantId == Guid.Empty)
        {
            // Without RLS on this path, the tenant predicate is the isolation. An
            // empty tenant would match nothing today, but it must never reach SQL.
            throw new ArgumentException("A finder query must name its tenant.", nameof(query));
        }

        // Fixed on the first page and carried in the cursor, so later pages score as the first did.
        DateTimeOffset asOf = Cursor.Precision(query.After?.AsOf ?? query.AsOf ?? clock.UtcNow);

        await using NpgsqlConnection connection = await dataSource
            .OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using NpgsqlTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);

        await EnterFinderRoleAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        TextChoice text = await ChooseTextAsync(query, connection, transaction, cancellationToken).ConfigureAwait(false);
        if (text.Query is not { } searched)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return FinderPage.Empty;
        }

        BuiltQuery built = SearchQueryBuilder.Build(searched with { AsOf = asOf });

        List<FinderItem> rows = [];
        await using (NpgsqlCommand command = new(built.Sql, connection, transaction))
        {
            foreach ((string name, object? value) in built.Parameters)
            {
                command.Parameters.Add(new NpgsqlParameter(name, value ?? DBNull.Value));
            }

            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(ReadItem(reader, query.Sort, query.DistanceUnit));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        // The query fetches one row more than a page, to learn whether there is a next page.
        // Said only when the corrected words found something: a word that found nothing says nothing.
        string? corrected = rows.Count > 0 ? text.Corrected : null;
        int pageSize = query.PageSize.Value;
        if (rows.Count <= pageSize)
        {
            return new FinderPage(rows, null, corrected);
        }

        List<FinderItem> page = rows.Take(pageSize).ToList();
        FinderItem last = page[^1];
        string nextCursor = new Cursor(last.SortValue, last.ListingId.Value, asOf).Encode();

        return new FinderPage(page, nextCursor, corrected);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Composed by SearchQueryBuilder from fixed fragments; every caller value is a bound parameter.")]
    public async Task<NeighbourhoodCounts> CountByNeighbourhoodAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.TenantId == Guid.Empty)
        {
            throw new ArgumentException("A finder query must name its tenant.", nameof(query));
        }

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);
        await EnterFinderRoleAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        // The same choice as the search's, so the map counts what the list shows.
        TextChoice text = await ChooseTextAsync(query, connection, transaction, cancellationToken).ConfigureAwait(false);
        if (text.Query is not { } searched)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return NeighbourhoodCounts.None;
        }

        BuiltQuery built = SearchQueryBuilder.BuildNeighbourhoodCounts(searched);

        Dictionary<Guid, int> counts = [];
        int online = 0;
        await using (NpgsqlCommand command = new(built.Sql, connection, transaction))
        {
            foreach ((string name, object? value) in built.Parameters)
            {
                command.Parameters.Add(new NpgsqlParameter(name, value ?? DBNull.Value));
            }

            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                int n = reader.GetInt32(2);
                if (reader.GetBoolean(0))
                {
                    online += n;
                }
                else if (!await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false))
                {
                    counts[reader.GetGuid(1)] = n;
                }
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new NeighbourhoodCounts(counts, online);
    }

    /// <summary>
    /// What a search runs, and the words it was corrected to, if it was (D113, D197):
    /// <list type="number">
    /// <item>the query itself, when it has no text or its words, as written, match a listing with
    /// its filters in the county's language;</item>
    /// <item>the words as any catalogue language reads them, when they match that way, since a
    /// listing's words are indexed in its own language;</item>
    /// <item>otherwise the words corrected against the catalogue's, in any language.</item>
    /// </list>
    /// No query at all when the words match nothing and none could be corrected, so nothing is
    /// searched.
    /// </summary>
    internal sealed record TextChoice(SearchQuery? Query, string? Corrected);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Composed by SearchQueryBuilder from fixed fragments; every caller value is a bound parameter.")]
    internal static async Task<TextChoice> ChooseTextAsync(SearchQuery query, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query.Text))
        {
            return new(query, null);
        }

        BuiltQuery probe = SearchQueryBuilder.BuildWordProbe(query);
        await using (NpgsqlCommand command = Command(probe, connection, transaction))
        {
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                return new(query, null);
            }
        }

        SearchQuery everywhere = query with { TextInEveryLanguage = true };
        await using (NpgsqlCommand command = Command(SearchQueryBuilder.BuildWordProbe(everywhere), connection, transaction))
        {
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                return new(everywhere, null);
            }
        }

        BuiltQuery correction = SearchQueryBuilder.BuildCorrection(query);
        await using (NpgsqlCommand command = Command(correction, connection, transaction))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                && !await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)
                && reader.GetBoolean(1))
            {
                string corrected = reader.GetString(0);
                return new(everywhere with { Text = corrected }, corrected);
            }
        }

        return new(null, null);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Composed by SearchQueryBuilder from fixed fragments; every caller value is a bound parameter.")]
    private static NpgsqlCommand Command(BuiltQuery built, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        NpgsqlCommand command = new(built.Sql, connection, transaction);
        foreach ((string name, object? value) in built.Parameters)
        {
            command.Parameters.Add(new NpgsqlParameter(name, value ?? DBNull.Value));
        }

        return command;
    }

    /// <summary>The role that may bypass RLS on the search table, and only that table.</summary>
    public const string FinderRole = "brighttime_finder";

    /// <summary>
    /// What every finder transaction runs first: the finder role, and the threshold a correction
    /// must reach, pinned so the meaning of <c>&lt;&lt;%</c> never rests on the server's
    /// configuration (D197). One round trip.
    /// </summary>
    public static readonly string TransactionSetup =
        $"set local role {FinderRole}; set local {SessionVariables.FuzzyThreshold} = " +
        SearchQueryBuilder.FuzzyThreshold.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Switches to the finder role, and sets its threshold, for the rest of this transaction.
    /// <c>SET LOCAL</c> reverts at commit or rollback, so a pooled connection never carries
    /// the bypass into the next request.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "TransactionSetup is built from constants only.")]
    private static async Task EnterFinderRoleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(TransactionSetup, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static FinderItem ReadItem(NpgsqlDataReader reader, SearchSort sort, DistanceUnit unit)
    {
        Guid listingId = reader.GetGuid(reader.GetOrdinal("listing_id"));
        Guid orgId = reader.GetGuid(reader.GetOrdinal("org_id"));
        string kindText = reader.GetString(reader.GetOrdinal("kind"));
        bool isFree = reader.GetBoolean(reader.GetOrdinal("is_free"));
        int costCents = reader.GetInt32(reader.GetOrdinal("cost_cents"));
        DateTimeOffset? nextStart = ReadNullable<DateTimeOffset>(reader, "next_start_at");
        DateTimeOffset? publishedAt = ReadNullable<DateTimeOffset>(reader, "published_at");
        double? distance = ReadNullable<double>(reader, "distance_m");
        double score = reader.GetFieldValue<double>(reader.GetOrdinal("score"));
        double textRank = reader.GetFieldValue<double>(reader.GetOrdinal("text_rank"));
        long interestOverlap = reader.GetFieldValue<long>(reader.GetOrdinal("interest_overlap"));
        double popularity = reader.GetFieldValue<double>(reader.GetOrdinal("popularity"));
        double? daysUntilStart = ReadNullable<double>(reader, "days_until_start");

        RankingFeatures features = new(textRank, distance, daysUntilStart, (int)interestOverlap, popularity);

        string sortValue = sort switch
        {
            SearchSort.Soonest => (nextStart ?? DateTimeOffset.MaxValue).ToString("O", CultureInfo.InvariantCulture),
            SearchSort.Nearest when distance is not null => distance.Value.ToString("R", CultureInfo.InvariantCulture),
            SearchSort.Newest => (publishedAt ?? DateTimeOffset.MinValue).ToString("O", CultureInfo.InvariantCulture),
            _ => score.ToString("0.000000", CultureInfo.InvariantCulture),
        };

        return new FinderItem(
            new ListingId(listingId),
            reader.GetString(reader.GetOrdinal("slug")),
            new OrganisationId(orgId),
            ParseKind(kindText),
            reader.GetString(reader.GetOrdinal("title")),
            reader.GetString(reader.GetOrdinal("summary")),
            costCents,
            isFree,
            nextStart,
            distance,
            score,
            RelevanceScorer.Explain(features, unit),
            sortValue,
            ReadNullable<DateTimeOffset>(reader, "next_deadline_at"),
            ReadNullable<Guid>(reader, "hero_media_id") is { } hero && !reader.IsDBNull(reader.GetOrdinal("hero_alt"))
                ? new ListingPicture(hero, reader.GetString(reader.GetOrdinal("hero_alt")))
                : null);
    }

    /// <summary>
    /// Typed read. <c>GetFieldValue</c> rather than a cast: Npgsql returns
    /// <c>timestamptz</c> through <c>GetValue</c> as <see cref="DateTime"/>, and a cast
    /// to <see cref="DateTimeOffset"/> fails at run time.
    /// </summary>
    private static T? ReadNullable<T>(NpgsqlDataReader reader, string column) where T : struct
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<T>(ordinal);
    }

    private static ListingKind ParseKind(string value) => value switch
    {
        "program" => ListingKind.Program,
        "event" => ListingKind.Event,
        "job" => ListingKind.Job,
        "resource" => ListingKind.Resource,
        _ => throw new InvalidOperationException($"Unknown listing kind '{value}' in the search read model."),
    };
}

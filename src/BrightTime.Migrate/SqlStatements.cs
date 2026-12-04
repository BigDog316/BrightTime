using System.Text.RegularExpressions;

namespace BrightTime.Migrate;

/// <summary>One statement of a migration, and where it starts in the file.</summary>
internal sealed record SqlStatement(int Offset, string Text);

/// <summary>
/// Splits a migration into statements at the semicolons that end them, as psql does, so the
/// runner knows which statement failed and on which line.
/// </summary>
/// <remarks>
/// A semicolon ends a statement unless it's inside a quoted string (<c>'…'</c>, with
/// <c>''</c>, or <c>E'…'</c>, with backslashes), a quoted name (<c>"…"</c>), a dollar-quoted
/// body (<c>$$…$$</c> or <c>$tag$…$tag$</c>), or a comment (<c>--</c> to the end of the line,
/// or <c>/* … */</c>, which nest). A SQL-standard function body (<c>begin atomic</c>) has
/// semicolons of its own, which psql tracks and this doesn't, so it's refused: write the body
/// dollar-quoted.
/// </remarks>
internal static partial class SqlStatements
{
    [GeneratedRegex(@"\bbegin\s+atomic\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BeginAtomic();

    /// <summary>The statements in <paramref name="sql"/>, without their semicolons or the space before them.</summary>
    public static IReadOnlyList<SqlStatement> Split(string sql)
    {
        List<SqlStatement> statements = [];
        int start = 0;
        int i = 0;
        bool code = false;
        while (i < sql.Length)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (c == '-' && next == '-')
            {
                int end = sql.IndexOf('\n', i);
                i = end < 0 ? sql.Length : end + 1;
            }
            else if (c == '/' && next == '*')
            {
                i = SkipBlockComment(sql, i);
            }
            else if (c == '\'')
            {
                bool escapes = i > 0 && (sql[i - 1] is 'E' or 'e') && (i < 2 || !IsIdentifier(sql[i - 2]));
                i = SkipQuoted(sql, i, '\'', escapes);
                code = true;
            }
            else if (c == '"')
            {
                i = SkipQuoted(sql, i, '"', escapes: false);
                code = true;
            }
            else if (c == '$' && (i == 0 || !IsIdentifier(sql[i - 1])) && DollarTag(sql, i) is { } tag)
            {
                int end = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                if (end < 0)
                {
                    throw new MigrationRefusedException($"A body opened with {tag} at character {i + 1} is never closed.");
                }

                i = end + tag.Length;
                code = true;
            }
            else if (c == ';')
            {
                Add(start, i);
                start = i + 1;
                code = false;
                i++;
            }
            else
            {
                code |= !char.IsWhiteSpace(c);
                i++;
            }
        }

        Add(start, sql.Length);
        return statements;

        void Add(int from, int to)
        {
            if (!code)
            {
                return;
            }

            // Leading space and trailing space go; comments before the statement stay, so the
            // position PostgreSQL reports counts from where the text starts.
            while (from < to && char.IsWhiteSpace(sql[from]))
            {
                from++;
            }

            while (to > from && char.IsWhiteSpace(sql[to - 1]))
            {
                to--;
            }

            string text = sql[from..to];
            if (BeginAtomic().IsMatch(text))
            {
                throw new MigrationRefusedException(
                    $"The statement at line {1 + sql.AsSpan(0, from).Count('\n')} has a begin atomic body, which the runner can't split. Write the body dollar-quoted.");
            }

            statements.Add(new SqlStatement(from, text));
        }
    }

    private static int SkipBlockComment(string sql, int i)
    {
        int depth = 0;
        while (i < sql.Length)
        {
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                depth++;
                i += 2;
            }
            else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
            {
                depth--;
                i += 2;
                if (depth == 0)
                {
                    return i;
                }
            }
            else
            {
                i++;
            }
        }

        throw new MigrationRefusedException("A /* comment is never closed.");
    }

    private static int SkipQuoted(string sql, int i, char quote, bool escapes)
    {
        int open = i;
        i++;
        while (i < sql.Length)
        {
            if (escapes && sql[i] == '\\')
            {
                i += 2;
            }
            else if (sql[i] == quote)
            {
                if (i + 1 < sql.Length && sql[i + 1] == quote)
                {
                    i += 2;
                }
                else
                {
                    return i + 1;
                }
            }
            else
            {
                i++;
            }
        }

        throw new MigrationRefusedException($"A quote opened at line {1 + sql.AsSpan(0, open).Count('\n')} is never closed.");
    }

    /// <summary><c>$$</c> or <c>$tag$</c> starting at <paramref name="i"/>, or null for a parameter such as <c>$1</c>.</summary>
    private static string? DollarTag(string sql, int i)
    {
        int j = i + 1;
        if (j < sql.Length && (char.IsAsciiLetter(sql[j]) || sql[j] == '_'))
        {
            while (j < sql.Length && (char.IsAsciiLetterOrDigit(sql[j]) || sql[j] == '_'))
            {
                j++;
            }
        }

        return j < sql.Length && sql[j] == '$' ? sql[i..(j + 1)] : null;
    }

    private static bool IsIdentifier(char c) => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '$';
}

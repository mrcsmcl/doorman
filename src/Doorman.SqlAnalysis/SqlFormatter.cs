using System.Text;
using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// A small, deterministic SQL formatter for the Console. It changes only blanks between tokens of plain statements: the
/// main clauses (SELECT, FROM, WHERE, GROUP BY, ORDER BY, HAVING, joins, UNION..., SET of an UPDATE, VALUES, RETURNING,
/// LIMIT, OFFSET, FETCH) start a line, indented by subquery level, and other runs of blanks become one space. Tokens,
/// their case, comments (and the blanks around them), places with no blank, procedural blocks and the text between
/// statements (';', '/' and GO lines) are kept as written. The result is checked to tokenize to the same tokens; when it
/// does not, or the text cannot be read, the input comes back unchanged. Formatting twice gives the same text.
/// </summary>
public static class SqlFormatter
{
    private const int IndentSize = 4;

    private static readonly HashSet<string> SetOperators = new(StringComparer.Ordinal) { "UNION", "INTERSECT", "EXCEPT", "MINUS" };

    private static readonly HashSet<string> JoinPrefixes = new(StringComparer.Ordinal) { "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "NATURAL", "OUTER" };

    /// <summary>The formatted text, or <paramref name="sql"/> itself when it cannot be formatted safely.</summary>
    public static string Format(string sql, DatabaseKind dialect)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (dialect is not (DatabaseKind.Oracle or DatabaseKind.SqlServer or DatabaseKind.PostgreSql or DatabaseKind.MySql) || sql.Length == 0)
        {
            return sql;
        }

        try
        {
            var tokens = SqlTokenizer.Tokenize(sql, dialect);
            var chunks = StatementSplitter.Split(sql, tokens, dialect);
            var formatted = Rebuild(sql, tokens, chunks, dialect);
            return SameTokens(tokens, SqlTokenizer.Tokenize(formatted, dialect)) ? formatted : sql;
        }
        catch (Exception)
        {
            return sql;
        }
    }

    private static string Rebuild(string sql, List<Token> tokens, List<Chunk> chunks, DatabaseKind dialect)
    {
        if (tokens.Count == 0)
        {
            return sql;
        }

        var newline = sql.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        // Gap k is the text between tokens k-1 and k. Only gaps inside one plain chunk are touched.
        var replacements = new Dictionary<int, string>();
        foreach (var chunk in chunks)
        {
            if (chunk.IsEmpty || chunk.Kind != ChunkKind.Plain)
            {
                continue;
            }

            FormatChunk(sql, tokens, chunk, dialect, newline, replacements);
        }

        var builder = new StringBuilder(sql.Length + 64);
        builder.Append(sql, 0, tokens[0].Start);
        for (var k = 0; k < tokens.Count; k++)
        {
            if (k > 0)
            {
                var gapStart = tokens[k - 1].End;
                if (replacements.TryGetValue(k, out var replacement))
                {
                    builder.Append(replacement);
                }
                else
                {
                    builder.Append(sql, gapStart, tokens[k].Start - gapStart);
                }
            }

            builder.Append(sql, tokens[k].Start, tokens[k].End - tokens[k].Start);
        }

        var tail = tokens[^1].End;
        builder.Append(sql, tail, sql.Length - tail);
        return builder.ToString();
    }

    private static void FormatChunk(
        string sql, List<Token> t, Chunk chunk, DatabaseKind dialect, string newline, Dictionary<int, string> replacements)
    {
        var isUpdate = t[chunk.FirstToken].IsWord("UPDATE");

        // One entry per open '(' of the chunk: true when it opens a subquery (its first token is SELECT or WITH).
        var groups = new Stack<bool>();
        for (var k = chunk.FirstToken; k < chunk.EndToken; k++)
        {
            var token = t[k];
            if (k > chunk.FirstToken && IsBlank(sql, t[k - 1].End, token.Start))
            {
                var subqueries = groups.Count(isSubquery => isSubquery);
                var clauseLevel = groups.Count == 0 || groups.Peek();
                replacements[k] = clauseLevel && StartsClause(t, k, chunk, isUpdate, dialect)
                    ? newline + new string(' ', subqueries * IndentSize)
                    : " ";
            }

            if (token.IsPunctuation('('))
            {
                var next = k + 1 < chunk.EndToken ? t[k + 1] : default;
                groups.Push(next.IsWord("SELECT") || next.IsWord("WITH"));
            }
            else if (token.IsPunctuation(')') && groups.Count > 0)
            {
                groups.Pop();
            }
        }
    }

    /// <summary>True when the gap is not empty and holds only blanks (no comment).</summary>
    private static bool IsBlank(string sql, int from, int to)
    {
        if (to <= from)
        {
            return false;
        }

        for (var i = from; i < to; i++)
        {
            if (!char.IsWhiteSpace(sql[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool StartsClause(List<Token> t, int k, Chunk chunk, bool isUpdate, DatabaseKind dialect)
    {
        var token = t[k];
        if (token.Kind != TokenKind.Word)
        {
            return false;
        }

        var previous = t[k - 1];
        var next = k + 1 < chunk.EndToken ? t[k + 1] : default;
        switch (token.Upper)
        {
            case "SELECT":
                return !previous.IsPunctuation('(');
            case "FROM":
                return !previous.IsWord("DELETE") && !previous.IsWord("DISTINCT");
            case "WHERE":
            case "HAVING":
            case "RETURNING":
            case "LIMIT":
            case "OFFSET":
            case "FETCH":
                return true;
            case "GROUP":
            case "ORDER":
                return next.IsWord("BY") && !previous.IsWord("WITHIN");
            case "VALUES":
                return !previous.IsWord("DEFAULT");
            case "SET":
                return isUpdate;
            case "JOIN":
                return !(previous.Kind == TokenKind.Word && JoinPrefixes.Contains(previous.Upper));
            case "INNER":
            case "NATURAL":
                return true;
            case "LEFT":
            case "RIGHT":
            case "FULL":
                return next.IsWord("JOIN") || next.IsWord("OUTER");
            case "CROSS":
                return next.IsWord("JOIN") || next.IsWord("APPLY");
            case "OUTER":
                return next.IsWord("APPLY");
            default:
                return SetOperators.Contains(token.Upper) && (token.Upper != "MINUS" || dialect == DatabaseKind.Oracle);
        }
    }

    private static bool SameTokens(List<Token> before, List<Token> after)
    {
        if (before.Count != after.Count)
        {
            return false;
        }

        for (var i = 0; i < before.Count; i++)
        {
            if (before[i].Kind != after[i].Kind || !string.Equals(before[i].Value, after[i].Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

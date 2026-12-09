using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>Best-effort extraction of the tables and views a statement names.</summary>
internal static class ReferenceCollector
{
    private static readonly HashSet<string> ReservedWords = new(StringComparer.Ordinal)
    {
        "SELECT", "FROM", "WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL",
        "APPLY", "ON", "USING", "WITH", "GROUP", "ORDER", "HAVING", "UNION", "INTERSECT", "EXCEPT", "MINUS",
        "SET", "VALUES", "WHEN", "THEN", "FOR", "INTO", "UPDATE", "DELETE", "MERGE", "AS", "AND", "OR", "NOT",
        "NULL", "TOP", "CONNECT", "START", "PIVOT", "UNPIVOT", "TABLESAMPLE", "OFFSET", "FETCH", "LIMIT",
        "LATERAL", "IF", "EXISTS",
    };

    private static readonly HashSet<string> RemoteFunctions = new(StringComparer.Ordinal)
    {
        "OPENQUERY", "OPENROWSET", "OPENDATASOURCE",
    };

    /// <summary>
    /// Collects names that follow FROM, JOIN, APPLY, INTO, USING, UPDATE, DELETE, MERGE, TABLE, VIEW and
    /// (for DDL) ON / RENAME ... TO, plus comma-separated tables in a FROM list. Distinct, in order of
    /// appearance, CTE names excluded.
    /// </summary>
    public static List<string> Collect(
        IReadOnlyList<Token> t,
        int first,
        int end,
        DatabaseKind dialect,
        bool isDdl,
        bool isRename,
        HashSet<string> ctes)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? name)
        {
            if (name is null || ctes.Contains(name) || !seen.Add(name))
            {
                return;
            }

            result.Add(name);
        }

        for (int i = first; i < end; i++)
        {
            var token = t[i];
            if (token.Kind != TokenKind.Word)
            {
                continue;
            }

            switch (token.Upper)
            {
                case "FROM":
                    CollectFromList(t, i + 1, end, dialect, Add);
                    break;

                case "JOIN":
                case "APPLY":
                case "INTO":
                case "USING":
                    Add(ParseName(t, i + 1, end, dialect, out _));
                    break;

                case "UPDATE":
                    if (!PrecededBy(t, first, i, "THEN", "FOR", "ON"))
                    {
                        Add(ParseName(t, i + 1, end, dialect, out _));
                    }

                    break;

                case "DELETE":
                    if (!PrecededBy(t, first, i, "THEN", "ON") && !WordAt(t, i + 1, end, "FROM"))
                    {
                        Add(ParseName(t, i + 1, end, dialect, out _));
                    }

                    break;

                case "MERGE":
                    if (!WordAt(t, i + 1, end, "INTO"))
                    {
                        Add(ParseName(t, i + 1, end, dialect, out _));
                    }

                    break;

                case "TABLE":
                case "VIEW":
                    Add(ParseName(t, SkipIfExists(t, i + 1, end), end, dialect, out _));
                    break;

                case "ON":
                    if (isDdl)
                    {
                        Add(ParseName(t, i + 1, end, dialect, out _));
                    }

                    break;

                case "TO":
                    if (isRename)
                    {
                        Add(ParseName(t, i + 1, end, dialect, out _));
                    }

                    break;

                case "RENAME":
                    if (i == first)
                    {
                        Add(ParseName(t, i + 1, end, dialect, out _));
                    }

                    break;
            }
        }

        return result;
    }

    /// <summary>Normalizes an identifier token: quotes and brackets removed, Oracle unquoted names upper-cased.</summary>
    public static string NormalizeIdentifier(Token token, DatabaseKind dialect) => token.Kind switch
    {
        TokenKind.QuotedIdentifier => token.Value[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal),
        TokenKind.BracketIdentifier => token.Value[1..^1].Replace("]]", "]", StringComparison.Ordinal),
        _ => dialect == DatabaseKind.Oracle ? token.Upper : token.Value,
    };

    private static void CollectFromList(IReadOnlyList<Token> t, int start, int end, DatabaseKind dialect, Action<string?> add)
    {
        int j = start;
        while (true)
        {
            string? name = ParseName(t, j, end, dialect, out j);
            if (name is null)
            {
                return;
            }

            add(name);

            if (WordAt(t, j, end, "AS"))
            {
                j++;
            }

            if (j < end && IsAliasCandidate(t[j]))
            {
                j++;
            }

            if (WordAt(t, j, end, "WITH") && j + 1 < end && t[j + 1].IsPunctuation('('))
            {
                j++;
            }

            if (j < end && t[j].IsPunctuation('('))
            {
                j = SqlTokenizer.SkipGroup(t, j, end);
                if (j < 0)
                {
                    return;
                }
            }

            if (j < end && t[j].IsPunctuation(','))
            {
                j++;
                continue;
            }

            return;
        }
    }

    /// <summary>
    /// Parses a (possibly qualified) name starting at <paramref name="start"/>. Oracle database links
    /// ("name@link") are dropped. Returns null when there is no name there.
    /// </summary>
    private static string? ParseName(IReadOnlyList<Token> t, int start, int end, DatabaseKind dialect, out int next)
    {
        next = start;
        if (start >= end || !t[start].IsIdentifier)
        {
            return null;
        }

        if (t[start].Kind == TokenKind.Word && ReservedWords.Contains(t[start].Upper))
        {
            return null;
        }

        var parts = new List<string> { NormalizeIdentifier(t[start], dialect) };
        int j = start + 1;
        while (j + 1 < end && t[j].IsPunctuation('.') && t[j + 1].IsIdentifier)
        {
            parts.Add(NormalizeIdentifier(t[j + 1], dialect));
            j += 2;
        }

        if (dialect == DatabaseKind.Oracle && j + 1 < end && t[j].IsPunctuation('@') && t[j + 1].IsIdentifier)
        {
            j += 2;
        }

        next = j;

        if (parts.Count == 1 && RemoteFunctions.Contains(parts[0].ToUpperInvariant()))
        {
            return null;
        }

        return string.Join('.', parts);
    }

    private static bool IsAliasCandidate(Token token) =>
        token.IsIdentifier && !(token.Kind == TokenKind.Word && ReservedWords.Contains(token.Upper));

    private static int SkipIfExists(IReadOnlyList<Token> t, int k, int end)
    {
        while (WordAt(t, k, end, "IF") || WordAt(t, k, end, "NOT") || WordAt(t, k, end, "EXISTS"))
        {
            k++;
        }

        return k;
    }

    private static bool PrecededBy(IReadOnlyList<Token> t, int first, int i, params string[] words)
    {
        if (i <= first)
        {
            return false;
        }

        return words.Contains(t[i - 1].Upper);
    }

    private static bool WordAt(IReadOnlyList<Token> t, int k, int end, string upper) =>
        k >= 0 && k < end && k < t.Count && t[k].IsWord(upper);
}

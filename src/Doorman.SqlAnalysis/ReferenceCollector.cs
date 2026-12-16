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

    /// <summary>PostgreSQL words between INTO and the new table's name (SELECT ... INTO TEMP TABLE t).</summary>
    private static readonly HashSet<string> PostgreSqlIntoOptions = new(StringComparer.Ordinal)
    {
        "TEMP", "TEMPORARY", "UNLOGGED", "TABLE",
    };

    /// <summary>PostgreSQL object kinds after ON in DDL (GRANT ... ON TABLE t, COMMENT ON COLUMN t.c): not names.</summary>
    private static readonly HashSet<string> PostgreSqlObjectKinds = new(StringComparer.Ordinal)
    {
        "ALL", "TABLE", "TABLES", "VIEW", "MATERIALIZED", "FOREIGN", "SEQUENCE", "SEQUENCES", "SCHEMA", "FUNCTION",
        "FUNCTIONS", "PROCEDURE", "PROCEDURES", "ROUTINE", "ROUTINES", "COLUMN", "TYPE", "TYPES", "DOMAIN", "DATABASE",
        "LARGE", "INDEX", "TRIGGER", "CONSTRAINT", "POLICY", "RULE", "EXTENSION", "ROLE", "LANGUAGE", "TABLESPACE",
        "SERVER", "AGGREGATE", "OPERATOR", "COLLATION", "CONVERSION", "EVENT", "PUBLICATION", "SUBSCRIPTION",
        "STATISTICS", "TEXT", "TRANSFORM", "CAST", "ACCESS",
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

                case "INTO" when dialect == DatabaseKind.PostgreSql:
                    int target = i + 1;
                    while (target < end && t[target].Kind == TokenKind.Word && PostgreSqlIntoOptions.Contains(t[target].Upper))
                    {
                        target++;
                    }

                    Add(ParseName(t, target, end, dialect, out _));
                    break;

                case "USING" when dialect == DatabaseKind.PostgreSql:
                    // DELETE ... USING a, b and MERGE ... USING s are table lists; in DDL USING names a method.
                    if (!isDdl)
                    {
                        CollectFromList(t, i + 1, end, dialect, Add);
                    }

                    break;

                case "TRUNCATE" when dialect == DatabaseKind.PostgreSql && i == first:
                    CollectNameList(t, WordAt(t, i + 1, end, "TABLE") ? i + 2 : i + 1, end, dialect, Add);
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

                case "TABLE" when dialect == DatabaseKind.PostgreSql:
                case "VIEW" when dialect == DatabaseKind.PostgreSql:
                    // DROP TABLE a, b and TRUNCATE TABLE a, b name several tables.
                    CollectNameList(t, SkipIfExists(t, i + 1, end), end, dialect, Add);
                    break;

                case "TABLE":
                case "VIEW":
                    Add(ParseName(t, SkipIfExists(t, i + 1, end), end, dialect, out _));
                    break;

                case "ON":
                    if (isDdl && !(dialect == DatabaseKind.PostgreSql && i + 1 < end && t[i + 1].Kind == TokenKind.Word
                        && PostgreSqlObjectKinds.Contains(t[i + 1].Upper)))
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

    /// <summary>
    /// Normalizes an identifier token: quotes and brackets removed, Oracle unquoted names upper-cased, PostgreSQL
    /// unquoted names lower-cased (ASCII letters only, as the server folds them).
    /// </summary>
    public static string NormalizeIdentifier(Token token, DatabaseKind dialect) => token.Kind switch
    {
        TokenKind.QuotedIdentifier => token.Value[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal),
        TokenKind.BracketIdentifier => token.Value[1..^1].Replace("]]", "]", StringComparison.Ordinal),
        _ => dialect switch
        {
            DatabaseKind.Oracle => token.Upper,
            DatabaseKind.PostgreSql => AsciiLower(token.Value),
            _ => token.Value,
        },
    };

    private static string AsciiLower(string value) =>
        string.Create(value.Length, value, static (span, source) =>
        {
            for (int k = 0; k < source.Length; k++)
            {
                span[k] = char.IsAsciiLetterUpper(source[k]) ? (char)(source[k] + 32) : source[k];
            }
        });

    /// <summary>Names separated by commas: "a, b, c".</summary>
    private static void CollectNameList(IReadOnlyList<Token> t, int start, int end, DatabaseKind dialect, Action<string?> add)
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
            if (j < end && t[j].IsPunctuation('*'))
            {
                j++; // PostgreSQL "name *" (descendant tables)
            }

            if (j + 1 < end && t[j].IsPunctuation(','))
            {
                j++;
                continue;
            }

            return;
        }
    }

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
        if (dialect == DatabaseKind.PostgreSql && start < end && t[start].IsWord("ONLY"))
        {
            start++; // FROM ONLY t, UPDATE ONLY t: ONLY excludes the child tables
        }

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

using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>A FROM source: its table (null for a derived table or a function) and its alias (null when none).</summary>
internal readonly record struct Source(string? Table, string? Alias);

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
    /// Words at a FROM list's own level that end the list (clauses, set operators, the next statement). Words that
    /// may appear inside a list item (ON, USING, CASE ... END, AS OF, PARTITION ...) are not here: when in doubt the
    /// scan goes on, so a later table is never missed.
    /// </summary>
    private static readonly HashSet<string> FromListEnds = new(StringComparer.Ordinal)
    {
        "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "INTERSECT", "EXCEPT", "MINUS", "WINDOW", "LIMIT", "OFFSET",
        "FETCH", "OPTION", "RETURNING", "RETURN", "CONNECT", "START", "INTO", "SET", "DO", "OUTPUT", "VALUES",
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "EXEC", "EXECUTE", "DECLARE", "BEGIN", "IF", "WHILE", "PRINT",
        "THROW", "RAISERROR",
    };

    /// <summary>Words after FOR that end a FROM list (FOR UPDATE, FOR XML...); FOR SYSTEM_TIME and PARTITION FOR do not.</summary>
    private static readonly HashSet<string> ForClauses = new(StringComparer.Ordinal)
    {
        "UPDATE", "XML", "JSON", "BROWSE", "SHARE", "NO", "KEY", "READ",
    };

    /// <summary>
    /// Collects names that follow FROM, JOIN, APPLY, INTO, USING, UPDATE, DELETE, MERGE, TABLE, VIEW and
    /// (for DDL) ON / RENAME ... TO, plus comma-separated tables in a FROM list. Distinct, in order of
    /// appearance, CTE names excluded. Keywords at the token indexes in <paramref name="skip"/> are ignored: the
    /// caller has already read the write target that follows them.
    /// </summary>
    public static List<string> Collect(
        IReadOnlyList<Token> t,
        int first,
        int end,
        DatabaseKind dialect,
        bool isDdl,
        bool isRename,
        HashSet<string> ctes,
        IReadOnlySet<int>? skip = null)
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

        // PostgreSQL opens the table an INSERT, UPDATE, DELETE or MERGE writes from the catalog, never from the WITH
        // list: "WITH t AS (...) DELETE FROM t" deletes from the real table t, so a target named like a CTE is kept.
        void AddTarget(string? name)
        {
            if (dialect == DatabaseKind.PostgreSql && name is not null && seen.Add(name))
            {
                result.Add(name);
                return;
            }

            Add(name);
        }

        for (int i = first; i < end; i++)
        {
            var token = t[i];
            if (token.Kind != TokenKind.Word || (skip is not null && skip.Contains(i)))
            {
                continue;
            }

            switch (token.Upper)
            {
                case "FROM":
                    if (dialect == DatabaseKind.PostgreSql && PrecededBy(t, first, i, "DELETE"))
                    {
                        AddTarget(ParseName(t, i + 1, end, dialect, out _));
                    }

                    CollectFromList(t, i + 1, end, dialect, Add);
                    break;

                case "INTO" when dialect == DatabaseKind.PostgreSql:
                    int target = i + 1;
                    while (target < end && t[target].Kind == TokenKind.Word && PostgreSqlIntoOptions.Contains(t[target].Upper))
                    {
                        target++;
                    }

                    AddTarget(ParseName(t, target, end, dialect, out _));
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
                        AddTarget(ParseName(t, i + 1, end, dialect, out _));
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
        TokenKind.QuotedIdentifier when token.Value[0] == '`' => token.Value[1..^1].Replace("``", "`", StringComparison.Ordinal),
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

    /// <summary>
    /// A FROM (or PostgreSQL USING) list that starts at <paramref name="start"/>, right after its keyword: the name
    /// that starts each comma-separated item. An item that does not start with a name (derived table, LATERAL,
    /// ROWS FROM, TABLE(...)) is skipped, not the end of the list; tables inside it are found by the main scan.
    /// </summary>
    private static void CollectFromList(IReadOnlyList<Token> t, int start, int end, DatabaseKind dialect, Action<string?> add)
    {
        if (start <= 0 || start >= end)
        {
            return;
        }

        int depth = t[start - 1].Depth;
        int j = start;
        while (j >= 0 && j < end)
        {
            if (dialect == DatabaseKind.PostgreSql && WordAt(t, j, end, "ROWS") && WordAt(t, j + 1, end, "FROM"))
            {
                j += 2; // ROWS FROM (f(), g()): functions, not a table
            }
            else if (ParseName(t, j, end, dialect, out int next) is { } name)
            {
                add(name);
                j = next;
            }

            j = NextListItem(t, j, end, depth);
        }
    }

    /// <summary>
    /// Index of the first token of the next item of a list at <paramref name="depth"/> (just after its ','), or -1
    /// when the list ends first: a token at a lower depth, a ';', or a word in <see cref="FromListEnds"/>.
    /// </summary>
    private static int NextListItem(IReadOnlyList<Token> t, int j, int end, int depth)
    {
        while (j >= 0 && j < end)
        {
            var token = t[j];
            if (token.Depth < depth || token.Kind == TokenKind.Semicolon)
            {
                return -1;
            }

            if (token.IsPunctuation('('))
            {
                j = SqlTokenizer.SkipGroup(t, j, end);
                continue;
            }

            if (token.Depth == depth && token.IsPunctuation(','))
            {
                return j + 1;
            }

            if (token.Depth == depth && token.Kind == TokenKind.Word && EndsFromList(t, j, end))
            {
                return -1;
            }

            j++;
        }

        return -1;
    }

    private static bool EndsFromList(IReadOnlyList<Token> t, int j, int end) =>
        FromListEnds.Contains(t[j].Upper)
        || (t[j].Upper == "FOR" && j + 1 < end && t[j + 1].Kind == TokenKind.Word && ForClauses.Contains(t[j + 1].Upper))
        || (t[j].Upper == "USING" && !(j + 1 < end && t[j + 1].IsPunctuation('('))); // DELETE ... USING list, not JOIN ... USING (cols)

    /// <summary>
    /// The sources named by the FROM lists, JOINs and APPLYs at <paramref name="depth"/> from <paramref name="start"/>
    /// on, with their aliases. <see cref="Source.Table"/> is null for a derived table, a function call or a rowset
    /// function, whose alias names no table.
    /// </summary>
    public static List<Source> SourcesAt(IReadOnlyList<Token> t, int start, int end, int depth, DatabaseKind dialect)
    {
        var sources = new List<Source>();
        for (int k = start; k < end; k++)
        {
            if (t[k].Depth != depth || t[k].Kind != TokenKind.Word)
            {
                continue;
            }

            if (t[k].Upper == "FROM")
            {
                int j = k + 1;
                while (j >= 0 && j < end)
                {
                    sources.Add(ReadSource(t, j, end, dialect, out j));
                    j = NextListItem(t, j, end, depth);
                }
            }
            else if (t[k].Upper is "JOIN" or "APPLY")
            {
                sources.Add(ReadSource(t, k + 1, end, dialect, out _));
            }
        }

        return sources;
    }

    /// <summary>One FROM source: its table (null when it is not a plain name) and its alias, if any.</summary>
    private static Source ReadSource(IReadOnlyList<Token> t, int j, int end, DatabaseKind dialect, out int next)
    {
        string? table = null;
        if (j < end && t[j].IsPunctuation('('))
        {
            j = SqlTokenizer.SkipGroup(t, j, end);
        }
        else
        {
            table = ParseName(t, j, end, dialect, out int after);
            if (table is null && j < end && t[j].IsIdentifier)
            {
                after = j + 1; // OPENQUERY(...) and other rowset functions
            }

            j = after;
            if (j < end && t[j].IsPunctuation('('))
            {
                table = null; // function call
                j = SqlTokenizer.SkipGroup(t, j, end);
            }
        }

        string? alias = null;
        if (j >= 0 && WordAt(t, j, end, "AS"))
        {
            j++;
        }

        if (j >= 0 && j < end && IsAliasCandidate(t[j]))
        {
            alias = NormalizeIdentifier(t[j], dialect);
            j++;
        }

        next = j;
        return new Source(table, alias);
    }

    /// <summary>
    /// Parses a (possibly qualified) name starting at <paramref name="start"/>. Oracle database links
    /// ("name@link") are dropped; Oracle ONLY (view) gives the view. Returns null when there is no name there,
    /// including TABLE(...) collection expressions.
    /// </summary>
    public static string? ParseName(IReadOnlyList<Token> t, int start, int end, DatabaseKind dialect, out int next)
    {
        next = start;
        if (dialect == DatabaseKind.PostgreSql && start < end && t[start].IsWord("ONLY"))
        {
            start++; // FROM ONLY t, UPDATE ONLY t: ONLY excludes the child tables
        }

        if (start + 1 < end && t[start].Kind == TokenKind.Word && t[start + 1].IsPunctuation('('))
        {
            if (t[start].Upper == "TABLE")
            {
                return null; // Oracle TABLE(collection): the tables are inside the parentheses
            }

            if (dialect == DatabaseKind.Oracle && t[start].Upper == "ONLY")
            {
                string? view = ParseName(t, start + 2, end, dialect, out int close);
                if (view is null || close >= end || !t[close].IsPunctuation(')'))
                {
                    return null;
                }

                next = close + 1;
                return view;
            }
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

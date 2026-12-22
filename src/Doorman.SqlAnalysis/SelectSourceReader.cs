using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>Why a statement is not a plain read of one table (see <see cref="SelectSourceReader"/>).</summary>
public enum SelectSourceRefusal
{
    None,

    /// <summary>Not exactly one plain SELECT (several statements, a write, SELECT INTO, row locking, bad SQL).</summary>
    NotSingleRead,

    /// <summary>WITH ... SELECT.</summary>
    CommonTableExpression,

    /// <summary>No FROM, or a name that could not be read.</summary>
    NoTable,

    /// <summary>A FROM list with more than one source (FROM a, b).</summary>
    MultipleTables,

    /// <summary>JOIN, APPLY, NATURAL, LATERAL.</summary>
    Join,

    /// <summary>A subquery in FROM.</summary>
    Subquery,

    /// <summary>A function in FROM (table-valued function, TABLE(...)).</summary>
    TableFunction,

    /// <summary>obj@dblink, four-part names, three-part names.</summary>
    RemoteObject,

    /// <summary>GROUP BY or HAVING.</summary>
    GroupBy,

    /// <summary>DISTINCT or UNIQUE.</summary>
    Distinct,

    /// <summary>UNION, INTERSECT, EXCEPT, MINUS.</summary>
    SetOperation,

    /// <summary>COUNT, SUM, AVG... in the select list.</summary>
    Aggregate,

    /// <summary>OVER (...) in the select list.</summary>
    WindowFunction,

    /// <summary>Anything else this reader does not follow (PIVOT, AS OF, PARTITION, MODEL...).</summary>
    Unsupported,
}

/// <summary>What one item of the select list is.</summary>
public enum SelectItemKind
{
    /// <summary>* or alias.*: every column of the table, in table order.</summary>
    Star,

    /// <summary>A bare column reference ([qualifier.]column), with or without an alias.</summary>
    Column,

    /// <summary>Anything else: an expression, a literal, a function, a subquery.</summary>
    Expression,
}

/// <summary>One item of the select list.</summary>
/// <param name="Column">For <see cref="SelectItemKind.Column"/>: the name, quotes removed.</param>
/// <param name="Quoted">The column name was quoted ("x" or [x]): it keeps its case.</param>
/// <param name="Alias">The alias written for the item, quotes removed; null when none.</param>
public sealed record SelectItem(SelectItemKind Kind, string? Column = null, bool Quoted = false, string? Alias = null);

/// <summary>A plain read of one table: the table as written and the select list, or why it is not one.</summary>
public sealed record SelectSource
{
    public SelectSourceRefusal Refusal { get; init; }

    /// <summary>The table name exactly as written ("SCHEMA.TABLE", quotes kept), for the provider's describe.</summary>
    public string? Table { get; init; }

    public IReadOnlyList<SelectItem> Items { get; init; } = [];

    public bool IsSingleTable => Refusal == SelectSourceRefusal.None;
}

/// <summary>
/// Tells whether a statement reads rows of exactly one table, so the Console can edit them: one plain SELECT (no WITH),
/// one table or view in FROM (optionally aliased, SQL Server table hints allowed), no JOIN, APPLY, second source, subquery or
/// function in FROM, no GROUP BY, HAVING, DISTINCT, UNION/INTERSECT/EXCEPT/MINUS, no aggregate and no window function in the
/// select list. WHERE, ORDER BY, TOP, OFFSET/FETCH and LIMIT are fine. When in doubt it refuses. Never throws.
/// </summary>
public static class SelectSourceReader
{
    private static readonly HashSet<string> Aggregates = new(StringComparer.Ordinal)
    {
        "COUNT", "COUNT_BIG", "SUM", "AVG", "MIN", "MAX", "LISTAGG", "STRING_AGG", "ARRAY_AGG", "JSON_AGG", "JSONB_AGG",
        "JSON_OBJECT_AGG", "JSONB_OBJECT_AGG", "XMLAGG", "STDDEV", "STDDEV_POP", "STDDEV_SAMP", "STDEV", "STDEVP", "VARIANCE",
        "VAR", "VARP", "VAR_POP", "VAR_SAMP", "BOOL_AND", "BOOL_OR", "EVERY", "BIT_AND", "BIT_OR", "CHECKSUM_AGG", "GROUPING",
        "GROUPING_ID", "MEDIAN", "PERCENTILE_CONT", "PERCENTILE_DISC", "COLLECT", "CORR", "COVAR_POP", "COVAR_SAMP",
        "APPROX_COUNT_DISTINCT", "MODE", "REGR_SLOPE", "REGR_INTERCEPT", "REGR_COUNT", "REGR_R2", "REGR_AVGX", "REGR_AVGY",
        "REGR_SXX", "REGR_SYY", "REGR_SXY", "GROUP_CONCAT", "JSON_ARRAYAGG", "JSON_OBJECTAGG", "ANY_VALUE", "BIT_XOR", "STD",
    };

    /// <summary>Words that may follow the table (and its alias) at the statement's own level.</summary>
    private static readonly HashSet<string> TailClauses = new(StringComparer.Ordinal)
    {
        "WHERE", "ORDER", "OFFSET", "FETCH", "LIMIT", "OPTION", "CONNECT", "START",
    };

    /// <summary>Words that end an alias-less table name (never an alias).</summary>
    private static readonly HashSet<string> NotAliases = new(StringComparer.Ordinal)
    {
        "WHERE", "ORDER", "OFFSET", "FETCH", "LIMIT", "OPTION", "CONNECT", "START", "GROUP", "HAVING", "UNION", "INTERSECT",
        "EXCEPT", "MINUS", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "OUTER", "NATURAL", "APPLY", "PIVOT",
        "UNPIVOT", "WITH", "FOR", "AS", "PARTITION", "SAMPLE", "TABLESAMPLE", "MODEL", "WINDOW", "INTO", "ON", "USING",
        "LATERAL", "MATCH_RECOGNIZE", "VERSIONS",
    };

    private static readonly HashSet<string> JoinWords = new(StringComparer.Ordinal)
    {
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "OUTER", "NATURAL", "APPLY", "LATERAL",
    };

    /// <summary>MySQL words between SELECT and the list that change how it runs, not what it returns.</summary>
    private static readonly HashSet<string> MySqlModifiers = new(StringComparer.Ordinal)
    {
        "HIGH_PRIORITY", "STRAIGHT_JOIN", "SQL_SMALL_RESULT", "SQL_BIG_RESULT", "SQL_BUFFER_RESULT", "SQL_NO_CACHE", "SQL_CACHE",
        "SQL_CALC_FOUND_ROWS",
    };

    private static readonly HashSet<string> SetOperators = new(StringComparer.Ordinal)
    {
        "UNION", "INTERSECT", "EXCEPT", "MINUS",
    };

    /// <summary>Reads <paramref name="sql"/> (one statement, a trailing ';' allowed).</summary>
    public static SelectSource Read(string sql, DatabaseKind dialect)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (dialect is not (DatabaseKind.Oracle or DatabaseKind.SqlServer or DatabaseKind.PostgreSql or DatabaseKind.MySql))
        {
            return Refuse(SelectSourceRefusal.NotSingleRead);
        }

        try
        {
            var analysis = new SqlAnalyzer().Analyze(sql, dialect);
            if (!analysis.IsReadOnly || analysis.Statements.Count != 1)
            {
                return Refuse(SelectSourceRefusal.NotSingleRead);
            }

            var tokens = SqlTokenizer.Tokenize(sql, dialect);
            var end = tokens.Count;
            while (end > 0 && tokens[end - 1].Kind == TokenKind.Semicolon)
            {
                end--;
            }

            return ReadCore(sql, tokens, end, dialect);
        }
        catch (SqlSyntaxException)
        {
            return Refuse(SelectSourceRefusal.NotSingleRead);
        }
    }

    private static SelectSource ReadCore(string sql, List<Token> t, int end, DatabaseKind dialect)
    {
        // A statement wrapped in parentheses ("(SELECT ...)") is left alone: it is often a set operation.
        if (end == 0 || !t[0].IsWord("SELECT"))
        {
            return Refuse(t.Count > 0 && t[0].IsWord("WITH") ? SelectSourceRefusal.CommonTableExpression : SelectSourceRefusal.Unsupported);
        }

        for (var k = 0; k < end; k++)
        {
            if (t[k].Kind == TokenKind.Semicolon)
            {
                return Refuse(SelectSourceRefusal.NotSingleRead);
            }

            if (t[k].Depth != 0 || t[k].Kind != TokenKind.Word)
            {
                continue;
            }

            var word = t[k].Upper;
            if (SetOperators.Contains(word))
            {
                return Refuse(SelectSourceRefusal.SetOperation);
            }

            if (word is "GROUP" or "HAVING")
            {
                return Refuse(SelectSourceRefusal.GroupBy);
            }

            if (word is "PIVOT" or "UNPIVOT" or "MODEL" or "MATCH_RECOGNIZE" or "WINDOW")
            {
                return Refuse(SelectSourceRefusal.Unsupported);
            }
        }

        var listStart = SkipSelectModifiers(t, 1, end, dialect, out var refusal);
        if (refusal != SelectSourceRefusal.None)
        {
            return Refuse(refusal);
        }

        var from = -1;
        for (var k = listStart; k < end; k++)
        {
            if (t[k].Depth == 0 && t[k].IsWord("FROM"))
            {
                from = k;
                break;
            }
        }

        if (from < 0 || from == listStart)
        {
            return Refuse(SelectSourceRefusal.NoTable);
        }

        var items = new List<SelectItem>();
        var itemStart = listStart;
        for (var k = listStart; k <= from; k++)
        {
            if (k == from || (t[k].Depth == 0 && t[k].IsPunctuation(',')))
            {
                if (k == itemStart)
                {
                    return Refuse(SelectSourceRefusal.Unsupported);
                }

                var item = ReadItem(t, itemStart, k, dialect, out refusal);
                if (refusal != SelectSourceRefusal.None)
                {
                    return Refuse(refusal);
                }

                items.Add(item);
                itemStart = k + 1;
            }
        }

        var table = ReadTable(sql, t, from + 1, end, dialect, out refusal);

        // A word that ends the FROM in one engine is an alias in another ("FROM a start, b" in SQL Server).
        if (refusal == SelectSourceRefusal.None && ReferenceCollector.SourcesAt(t, from, end, 0, dialect).Count != 1)
        {
            refusal = SelectSourceRefusal.MultipleTables;
        }

        return refusal != SelectSourceRefusal.None ? Refuse(refusal) : new SelectSource { Table = table, Items = items };
    }

    /// <summary>Skips ALL and SQL Server TOP; refuses DISTINCT/UNIQUE. Returns where the select list starts.</summary>
    private static int SkipSelectModifiers(List<Token> t, int k, int end, DatabaseKind dialect, out SelectSourceRefusal refusal)
    {
        refusal = SelectSourceRefusal.None;
        while (k < end)
        {
            if (t[k].IsWord("DISTINCT") || t[k].IsWord("UNIQUE") || t[k].IsWord("DISTINCTROW"))
            {
                refusal = SelectSourceRefusal.Distinct;
                return k;
            }

            if (t[k].IsWord("ALL")
                || (dialect == DatabaseKind.MySql && t[k].Kind == TokenKind.Word && MySqlModifiers.Contains(t[k].Upper)))
            {
                k++;
                continue;
            }

            if (dialect == DatabaseKind.SqlServer && t[k].IsWord("TOP"))
            {
                k++;
                if (k < end && t[k].IsPunctuation('('))
                {
                    k = SqlTokenizer.SkipGroup(t, k, end);
                    if (k < 0)
                    {
                        refusal = SelectSourceRefusal.Unsupported;
                        return 0;
                    }
                }
                else if (k < end && t[k].Kind == TokenKind.Number)
                {
                    k++;
                }
                else
                {
                    refusal = SelectSourceRefusal.Unsupported;
                    return k;
                }

                if (k < end && t[k].IsWord("PERCENT"))
                {
                    k++;
                }

                if (k + 1 < end && t[k].IsWord("WITH") && t[k + 1].IsWord("TIES"))
                {
                    k += 2;
                }

                continue;
            }

            break;
        }

        return k;
    }

    /// <summary>Reads one select-list item from tokens [start, end).</summary>
    private static SelectItem ReadItem(List<Token> t, int start, int end, DatabaseKind dialect, out SelectSourceRefusal refusal)
    {
        refusal = SelectSourceRefusal.None;
        for (var k = start; k < end; k++)
        {
            // A scalar subquery is one value per row, whatever it does inside.
            if (t[k].IsPunctuation('(') && k + 1 < end && (t[k + 1].IsWord("SELECT") || t[k + 1].IsWord("WITH")))
            {
                var after = SqlTokenizer.SkipGroup(t, k, end);
                if (after < 0)
                {
                    refusal = SelectSourceRefusal.Unsupported;
                    return new SelectItem(SelectItemKind.Expression);
                }

                k = after - 1;
                continue;
            }

            if (t[k].Kind != TokenKind.Word)
            {
                continue;
            }

            var next = k + 1 < end ? t[k + 1] : default;
            if (t[k].Upper == "OVER" && k > start && (next.IsPunctuation('(') || next.Kind == TokenKind.Word))
            {
                refusal = SelectSourceRefusal.WindowFunction;
                return new SelectItem(SelectItemKind.Expression);
            }

            if (Aggregates.Contains(t[k].Upper) && next.IsPunctuation('(') && (k == start || !t[k - 1].IsPunctuation('.')))
            {
                refusal = SelectSourceRefusal.Aggregate;
                return new SelectItem(SelectItemKind.Expression);
            }
        }

        // "*" or "q.*" (and "s.q.*").
        if (t[end - 1].IsPunctuation('*') && IsDottedPath(t, start, end - 1, allowEmpty: true))
        {
            return new SelectItem(SelectItemKind.Star);
        }

        // [q.]column [[AS] alias]
        var nameEnd = DottedPathEnd(t, start, end);
        if (nameEnd > start)
        {
            var column = t[nameEnd - 1];
            if (nameEnd == end)
            {
                return ColumnItem(column, dialect, alias: null);
            }

            var aliasAt = t[nameEnd].IsWord("AS") ? nameEnd + 1 : nameEnd;
            if (aliasAt == end - 1 && IsAlias(t[aliasAt], dialect))
            {
                return ColumnItem(column, dialect, Unquote(t[aliasAt]));
            }
        }

        // An expression: its alias is the last identifier after AS, or a bare identifier after a closing token.
        string? expressionAlias = null;
        if (end - start >= 2 && IsAlias(t[end - 1], dialect) && t[end - 1].Depth == t[start].Depth)
        {
            var before = t[end - 2];
            if (before.IsWord("AS") || before.Kind is TokenKind.Text or TokenKind.Number or TokenKind.QuotedIdentifier
                    or TokenKind.BracketIdentifier || before.IsPunctuation(')') || before.Kind == TokenKind.Word)
            {
                expressionAlias = Unquote(t[end - 1]);
            }
        }

        if (dialect == DatabaseKind.SqlServer && end - start >= 3 && t[start].IsIdentifier && t[start + 1].IsPunctuation('='))
        {
            expressionAlias = Unquote(t[start]);
        }

        return new SelectItem(SelectItemKind.Expression, Alias: expressionAlias);
    }

    private static SelectItem ColumnItem(Token column, DatabaseKind dialect, string? alias) =>
        new(SelectItemKind.Column, Unquote(column), column.Kind != TokenKind.Word, alias);

    /// <summary>
    /// Reads the FROM source starting at <paramref name="k"/>: one name (at most SCHEMA.TABLE), an optional alias and SQL
    /// Server table hints, then the end or a clause in <see cref="TailClauses"/>.
    /// </summary>
    private static string? ReadTable(string sql, List<Token> t, int k, int end, DatabaseKind dialect, out SelectSourceRefusal refusal)
    {
        refusal = SelectSourceRefusal.None;
        if (k >= end)
        {
            refusal = SelectSourceRefusal.NoTable;
            return null;
        }

        if (t[k].IsPunctuation('('))
        {
            refusal = SelectSourceRefusal.Subquery;
            return null;
        }

        if (dialect == DatabaseKind.PostgreSql && t[k].IsWord("ONLY"))
        {
            refusal = SelectSourceRefusal.Unsupported;
            return null;
        }

        if (t[k].IsWord("LATERAL"))
        {
            refusal = SelectSourceRefusal.Join;
            return null;
        }

        var nameEnd = DottedPathEnd(t, k, end);
        if (nameEnd == k)
        {
            refusal = SelectSourceRefusal.NoTable;
            return null;
        }

        var parts = (nameEnd - k + 1) / 2;
        if (parts > 2)
        {
            refusal = SelectSourceRefusal.RemoteObject;
            return null;
        }

        if (nameEnd < end && t[nameEnd].IsPunctuation('@'))
        {
            refusal = SelectSourceRefusal.RemoteObject;
            return null;
        }

        if (nameEnd < end && t[nameEnd].IsPunctuation('('))
        {
            refusal = SelectSourceRefusal.TableFunction;
            return null;
        }

        if (t[k].IsWord("TABLE") && nameEnd == k + 1)
        {
            refusal = SelectSourceRefusal.TableFunction;
            return null;
        }

        var name = sql[t[k].Start..t[nameEnd - 1].End];
        var next = nameEnd;
        if (next < end && t[next].IsWord("AS"))
        {
            next++;
            if (next >= end || !IsAlias(t[next], dialect))
            {
                refusal = SelectSourceRefusal.Unsupported;
                return null;
            }

            next++;
        }
        else if (next < end && IsAlias(t[next], dialect) && t[next].Depth == 0)
        {
            next++;
        }

        if (dialect == DatabaseKind.SqlServer && next + 1 < end && t[next].IsWord("WITH") && t[next + 1].IsPunctuation('('))
        {
            next = SqlTokenizer.SkipGroup(t, next + 1, end);
            if (next < 0)
            {
                refusal = SelectSourceRefusal.Unsupported;
                return null;
            }
        }

        if (next >= end)
        {
            return name;
        }

        var follow = t[next];
        if (follow.IsPunctuation(','))
        {
            refusal = SelectSourceRefusal.MultipleTables;
        }
        else if (follow.Kind == TokenKind.Word && JoinWords.Contains(follow.Upper))
        {
            refusal = SelectSourceRefusal.Join;
        }
        else if (follow.Kind != TokenKind.Word || !TailClauses.Contains(follow.Upper))
        {
            refusal = SelectSourceRefusal.Unsupported;
        }

        return refusal == SelectSourceRefusal.None ? name : null;
    }

    /// <summary>The end of an identifier path "a", "a.b", "a.b.c" starting at <paramref name="k"/>; k itself when none.</summary>
    private static int DottedPathEnd(List<Token> t, int k, int end)
    {
        if (k >= end || !t[k].IsIdentifier)
        {
            return k;
        }

        var last = k + 1;
        while (last + 1 < end && t[last].IsPunctuation('.') && t[last + 1].IsIdentifier)
        {
            last += 2;
        }

        return last;
    }

    /// <summary>True when [start, end) is "a." / "a.b." (a path followed by a dot), or empty when allowed.</summary>
    private static bool IsDottedPath(List<Token> t, int start, int end, bool allowEmpty)
    {
        if (start == end)
        {
            return allowEmpty;
        }

        if (!t[end - 1].IsPunctuation('.'))
        {
            return false;
        }

        return DottedPathEnd(t, start, end - 1) == end - 1;
    }

    /// <summary>An identifier that can be an alias here: quoted, or a word that is not a clause keyword.</summary>
    private static bool IsAlias(Token token, DatabaseKind dialect) =>
        token.Kind is TokenKind.QuotedIdentifier or TokenKind.BracketIdentifier
        || (token.Kind == TokenKind.Word && !NotAliases.Contains(token.Upper) && !token.Upper.StartsWith('@')
            && !(dialect == DatabaseKind.Oracle && token.Upper is "ROWNUM" or "ROWID"));

    private static string Unquote(Token token) => token.Kind switch
    {
        TokenKind.QuotedIdentifier when token.Value[0] == '`' => token.Value[1..^1].Replace("``", "`", StringComparison.Ordinal),
        TokenKind.QuotedIdentifier => token.Value[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal),
        TokenKind.BracketIdentifier => token.Value[1..^1].Replace("]]", "]", StringComparison.Ordinal),
        _ => token.Value,
    };

    private static SelectSource Refuse(SelectSourceRefusal refusal) => new() { Refusal = refusal };
}

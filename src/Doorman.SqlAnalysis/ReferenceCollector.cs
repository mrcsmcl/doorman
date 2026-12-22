using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// A FROM source: its table (null for a derived table or a function), its alias (null when none), the token its name
/// starts at, and whether the name could be a CTE's (<see cref="ReferenceCollector.ParseName(IReadOnlyList{Token}, int, int, DatabaseKind, out int, out bool)"/>).
/// </summary>
internal readonly record struct Source(string? Table, string? Alias, int Index = 0, bool Plain = false);

/// <summary>What <see cref="ReferenceCollector.Collect"/> found.</summary>
/// <param name="Names">Tables and views, distinct, in order of appearance.</param>
/// <param name="Ctes">CTEs named where a table could be.</param>
/// <param name="Unreadable">
/// Something in a FROM position was not understood: a table may be missing from the list, so the statement must be refused.
/// </param>
/// <param name="RunsCode">
/// Oracle: a function is a source by itself, FROM f(x), not TABLE(f(x)). It can be a SQL macro or a polymorphic function,
/// whose query is not in sight.
/// </param>
internal sealed record References(List<string> Names, HashSet<Cte> Ctes, bool Unreadable, bool RunsCode = false);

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

    /// <summary>Words of <see cref="ReservedWords"/> that each server accepts, unquoted, as the name of a table.</summary>
    private static readonly HashSet<string> OracleTableNames = new(StringComparer.Ordinal)
    {
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL", "APPLY", "USING", "EXCEPT", "WHEN", "MERGE",
        "TOP", "PIVOT", "UNPIVOT", "TABLESAMPLE", "OFFSET", "FETCH", "LIMIT", "LATERAL", "IF",
    };

    private static readonly HashSet<string> SqlServerTableNames = new(StringComparer.Ordinal)
    {
        "NATURAL", "APPLY", "USING", "MINUS", "CONNECT", "START", "OFFSET", "LIMIT", "LATERAL",
    };

    private static readonly HashSet<string> PostgreSqlTableNames = new(StringComparer.Ordinal)
    {
        "APPLY", "MINUS", "SET", "VALUES", "UPDATE", "DELETE", "MERGE", "TOP", "CONNECT", "START", "PIVOT", "UNPIVOT",
        "IF", "EXISTS",
    };

    private static readonly HashSet<string> RemoteFunctions = new(StringComparer.Ordinal)
    {
        "OPENQUERY", "OPENROWSET", "OPENDATASOURCE",
    };

    /// <summary>Table functions that are part of the language: no schema, and never the name of a table before a '('.</summary>
    private static readonly HashSet<string> OracleTableFunctions = new(StringComparer.Ordinal)
    {
        "XMLTABLE", "JSON_TABLE", "THE",
    };

    private static readonly HashSet<string> SqlServerTableFunctions = new(StringComparer.Ordinal)
    {
        "OPENJSON", "OPENXML", "STRING_SPLIT", "GENERATE_SERIES", "REGEXP_SPLIT_TO_TABLE", "REGEXP_MATCHES",
    };

    /// <summary>EXTRACT(YEAR FROM d) and the like: what follows their FROM is a value.</summary>
    private static readonly HashSet<string> FunctionsWithFrom = new(StringComparer.Ordinal)
    {
        "EXTRACT", "TRIM", "SUBSTRING", "OVERLAY",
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
    /// Words at a FROM list's own level that end the list (clauses, set operators, the next statement). Only words the
    /// server reserves: any other one may be an alias or a column there ("FROM a start, b" in SQL Server), and ending the
    /// list at it would miss the tables after it. When in doubt the scan goes on.
    /// </summary>
    private static readonly HashSet<string> FromListEnds = new(StringComparer.Ordinal)
    {
        "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "INTERSECT", "INTO", "SELECT",
    };

    private static readonly HashSet<string> OracleFromListEnds = new(StringComparer.Ordinal)
    {
        "MINUS", "SET", "VALUES", "INSERT", "UPDATE", "DELETE",
    };

    private static readonly HashSet<string> SqlServerFromListEnds = new(StringComparer.Ordinal)
    {
        "EXCEPT", "OPTION", "FETCH", "RETURN", "SET", "VALUES", "INSERT", "UPDATE", "DELETE", "MERGE", "EXEC", "EXECUTE",
        "DECLARE", "BEGIN", "IF", "WHILE", "PRINT", "RAISERROR", "CREATE", "ALTER", "DROP", "TRUNCATE",
    };

    private static readonly HashSet<string> PostgreSqlFromListEnds = new(StringComparer.Ordinal)
    {
        "EXCEPT", "WINDOW", "LIMIT", "OFFSET", "FETCH", "RETURNING", "DO",
    };

    /// <summary>
    /// Collects names that follow FROM, JOIN, APPLY, INTO, USING, UPDATE, DELETE, MERGE, TABLE, VIEW and
    /// (for DDL) ON / RENAME ... TO, plus every table of a FROM list, joins in parentheses included. Distinct, in order
    /// of appearance, names that mean a CTE where they stand excluded. Keywords at the token indexes in
    /// <paramref name="skip"/> are ignored: the caller has already read the write target that follows them.
    /// </summary>
    public static References Collect(
        IReadOnlyList<Token> t,
        int first,
        int end,
        DatabaseKind dialect,
        bool isDdl,
        bool isRename,
        CteScopes ctes,
        IReadOnlySet<int>? skip = null) =>
        new Collector(t, first, end, dialect, isDdl, isRename, ctes, skip).Run();

    /// <summary>
    /// Adds a name to the list. SQL Server compares names by the database collation, which commonly ignores the width of a
    /// character: a name written with full-width letters is listed in its plain form too.
    /// </summary>
    public static void AddName(List<string> names, HashSet<string> seen, string name, DatabaseKind dialect)
    {
        if (seen.Add(name))
        {
            names.Add(name);
        }

        if (dialect != DatabaseKind.SqlServer || System.Text.Ascii.IsValid(name))
        {
            return;
        }

        string plain = string.Join('.', name.Normalize(System.Text.NormalizationForm.FormKC).Split('.').Select(part => part.TrimEnd(' ')));
        if (seen.Add(plain))
        {
            names.Add(plain);
        }
    }

    /// <summary>One run of <see cref="Collect"/> over the tokens [first, end).</summary>
    private sealed class Collector(
        IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect, bool isDdl, bool isRename, CteScopes ctes, IReadOnlySet<int>? skip)
    {
        private readonly List<string> _names = [];
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<Cte> _ctes = [];

        /// <summary>FROM tokens of PostgreSQL "ROWS FROM (f(), g())" read as a source: functions, not a table list.</summary>
        private readonly HashSet<int> _functionFroms = [];

        /// <summary>
        /// Depths where a MERGE (false) or a PostgreSQL DELETE (true) waits for its own USING, which names sources. Any
        /// other USING ( ... ) is the column list of a JOIN.
        /// </summary>
        private readonly Dictionary<int, bool> _pendingUsing = [];

        private bool _unreadable;
        private bool _runsCode;

        public References Run()
        {
            for (int i = first; i < end; i++)
            {
                Visit(i);
            }

            return new References(_names, _ctes, _unreadable, _runsCode);
        }

        private void Visit(int i)
        {
            var token = t[i];
            if (token.Kind == TokenKind.Semicolon || token.IsPunctuation(')'))
            {
                _pendingUsing.Remove(token.Kind == TokenKind.Semicolon ? token.Depth : token.Depth + 1);
                return;
            }

            // "x.join" and "AS join" are names, not clauses. A FROM there is still looked at, without demanding a table.
            bool named = i > first && IsName(t, i);
            if (token.Kind != TokenKind.Word || (named && token.Upper is not ("FROM" or "TABLE" or "VIEW")))
            {
                return;
            }

            if (token.Upper == "MERGE" && !WordAt(t, i + 1, end, "JOIN"))
            {
                _pendingUsing[token.Depth] = false;
            }

            if (skip is not null && skip.Contains(i))
            {
                return;
            }

            switch (token.Upper)
            {
                case "FROM":
                    VisitFrom(i, named);
                    break;

                case "JOIN":
                    VisitJoin(i);
                    break;

                case "APPLY":
                    if (dialect != DatabaseKind.PostgreSql && PrecededBy(t, first, i, "CROSS", "OUTER"))
                    {
                        VisitJoin(i);
                    }

                    break;

                case "USING":
                    VisitUsing(i);
                    break;

                case "INTO":
                    int target = i + 1;
                    while (dialect == DatabaseKind.PostgreSql && target < end && t[target].Kind == TokenKind.Word
                        && PostgreSqlIntoOptions.Contains(t[target].Upper))
                    {
                        target++;
                    }

                    Target(target, strict: PrecededBy(t, first, i, "INSERT", "MERGE"));
                    break;

                case "TRUNCATE" when dialect == DatabaseKind.PostgreSql && i == first:
                    NameList(WordAt(t, i + 1, end, "TABLE") ? i + 2 : i + 1);
                    break;

                case "UPDATE":
                    // Not a statement: FOR [NO KEY] UPDATE, ON UPDATE, DO UPDATE SET and MERGE ... THEN UPDATE SET.
                    if (!PrecededBy(t, first, i, "FOR", "KEY", "ON", "DO")
                        && !(PrecededBy(t, first, i, "THEN") && WordAt(t, i + 1, end, "SET")))
                    {
                        Target(i + 1, StartsStatement(i));
                    }

                    break;

                case "DELETE":
                    // Not a statement either: Oracle MERGE ... UPDATE SET ... DELETE WHERE.
                    if (!PrecededBy(t, first, i, "ON") && !WordAt(t, i + 1, end, "FROM") && !WordAt(t, i + 1, end, "WHERE")
                        && !(PrecededBy(t, first, i, "THEN") && WordAt(t, i + 1, end, "WHEN")))
                    {
                        Target(i + 1, StartsStatement(i) && dialect != DatabaseKind.PostgreSql);
                    }

                    break;

                case "MERGE":
                    if (!WordAt(t, i + 1, end, "INTO"))
                    {
                        Name(i + 1);
                    }

                    break;

                case "TABLE" when dialect == DatabaseKind.PostgreSql:
                case "VIEW" when dialect == DatabaseKind.PostgreSql:
                    // DROP TABLE a, b and TRUNCATE TABLE a, b name several tables; "TABLE t" is also a query.
                    if (!NameList(SkipIfExists(t, i + 1, end)) && token.Upper == "TABLE" && !isDdl && !named)
                    {
                        _unreadable = true;
                    }

                    break;

                case "TABLE":
                case "VIEW":
                    Name(SkipIfExists(t, i + 1, end));
                    break;

                case "ON":
                    if (isDdl && !(dialect == DatabaseKind.PostgreSql && i + 1 < end && t[i + 1].Kind == TokenKind.Word
                        && PostgreSqlObjectKinds.Contains(t[i + 1].Upper)))
                    {
                        Name(i + 1);
                    }

                    break;

                case "TO":
                    if (isRename)
                    {
                        Name(i + 1);
                    }

                    break;

                case "RENAME":
                    if (i == first)
                    {
                        Name(i + 1);
                    }

                    break;
            }
        }

        private void VisitFrom(int i, bool named)
        {
            if (_functionFroms.Contains(i) || IsNthValueFrom(i))
            {
                return;
            }

            if (named || !IsQueryFrom(i))
            {
                if (!named && IsFunctionFrom(i))
                {
                    return;
                }

                // IS DISTINCT FROM x, REVOKE ... FROM u, FOR VALUES FROM (1) TO (2): not a table list.
                for (int j = i + 1; j >= 0 && j < end; j = NextListItem(t, j, end, t[i].Depth, dialect))
                {
                    Name(j);
                }

                return;
            }

            bool delete = PrecededBy(t, first, i, "DELETE");
            if (delete)
            {
                Target(i + 1, strict: true);
                if (dialect != DatabaseKind.PostgreSql)
                {
                    return;
                }

                // DELETE is not reserved in PostgreSQL ("SELECT delete FROM a, b"), so the list is read as well.
                _pendingUsing[t[i].Depth] = true;
            }

            _unreadable |= !SourceList(i + 1, t[i].Depth);
        }

        private void VisitJoin(int i)
        {
            // Without a source it is a query hint (OPTION (HASH JOIN, LOOP JOIN)) or a name; the server takes no such join.
            if (i + 1 >= end || t[i + 1].IsPunctuation(',') || t[i + 1].IsPunctuation(')') || t[i + 1].IsWord("FROM"))
            {
                return;
            }

            _unreadable |= Source(i + 1, target: false) < 0;
        }

        private void VisitUsing(int i)
        {
            if (!isDdl && _pendingUsing.Remove(t[i].Depth, out bool isList))
            {
                _unreadable |= isList ? !SourceList(i + 1, t[i].Depth) : Source(i + 1, target: false) < 0;
            }
            else if (!(isDdl && dialect == DatabaseKind.PostgreSql))
            {
                Name(i + 1); // in PostgreSQL DDL, USING names a method
            }
        }

        /// <summary>
        /// Whether the FROM at <paramref name="i"/> starts a table list: a SELECT, UPDATE or DELETE comes before it at its
        /// own level. "x IS [NOT] DISTINCT FROM y" is an operator.
        /// </summary>
        private bool IsQueryFrom(int i)
        {
            if (isDdl && (t[first].IsWord("REVOKE") || t[first].IsWord("GRANT") || WordAt(t, first + 1, end, "DEFAULT")))
            {
                return false;
            }

            if (PrecededBy(t, first, i, "DISTINCT"))
            {
                int at = i - 2;
                at -= at > first && t[at].IsWord("NOT") ? 1 : 0;
                if (at > first && t[at].IsWord("IS") && !t[at - 1].IsPunctuation('.'))
                {
                    return false;
                }
            }

            int depth = t[i].Depth;
            for (int k = i - 1; k >= first && t[k].Depth >= depth; k--)
            {
                if (t[k].Depth != depth)
                {
                    continue;
                }

                if (t[k].Kind == TokenKind.Semicolon || (t[k].IsPunctuation('(') && k + 1 == i))
                {
                    return false;
                }

                if (t[k].Kind == TokenKind.Word && t[k].Upper is "SELECT" or "UPDATE" or "DELETE")
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The FROM at <paramref name="i"/>, not of a query, is inside EXTRACT(...), TRIM(...) and the like.</summary>
        private bool IsFunctionFrom(int i)
        {
            int open = i - 1;
            while (open >= first && t[open].Depth >= t[i].Depth)
            {
                open--;
            }

            return open - 1 >= first && t[open].IsPunctuation('(') && t[open - 1].Kind == TokenKind.Word
                && FunctionsWithFrom.Contains(t[open - 1].Upper);
        }

        /// <summary>Oracle NTH_VALUE(x, 2) FROM FIRST | LAST [RESPECT | IGNORE NULLS] OVER (...).</summary>
        private bool IsNthValueFrom(int i)
        {
            if (dialect != DatabaseKind.Oracle || i == first || !t[i - 1].IsPunctuation(')')
                || !(WordAt(t, i + 1, end, "FIRST") || WordAt(t, i + 1, end, "LAST")))
            {
                return false;
            }

            int k = i + 2;
            if ((WordAt(t, k, end, "RESPECT") || WordAt(t, k, end, "IGNORE")) && WordAt(t, k + 1, end, "NULLS"))
            {
                k += 2;
            }

            return WordAt(t, k, end, "OVER") && k + 1 < end && t[k + 1].IsPunctuation('(');
        }

        /// <summary>UPDATE or DELETE at <paramref name="i"/> is the statement, not a column of that name.</summary>
        private bool StartsStatement(int i) =>
            !isDdl
            && (i == first || t[i - 1].IsPunctuation('(') || t[i - 1].IsPunctuation(')'))
            && !(i + 1 < end && t[i + 1].IsPunctuation(')'));

        /// <summary>The table that a write names.</summary>
        private void Target(int j, bool strict)
        {
            if (dialect == DatabaseKind.SqlServer)
            {
                // The statement's own target was read by SqlServerWriteTarget; this one is inside a batch, or after an INTO.
                if (ParseName(t, j, end, dialect, out _) is { } name)
                {
                    AddName(_names, _seen, name, dialect);
                }
            }
            else if (Source(j, target: true) < 0)
            {
                _unreadable |= strict;
            }
        }

        private void Name(int j)
        {
            if (ParseName(t, j, end, dialect, out int next, out bool plain) is { } name)
            {
                Add(name, j, plain && !IsCall(next));
            }
        }

        /// <summary>Adds a name unless it means a CTE at token <paramref name="index"/>.</summary>
        private void Add(string name, int index, bool plain)
        {
            if (plain && ctes.Find(name, index) is { } cte)
            {
                _ctes.Add(cte);
                return;
            }

            AddName(_names, _seen, name, dialect);
        }

        /// <summary>Names separated by commas: "a, b, c". False when there is none.</summary>
        private bool NameList(int j)
        {
            bool any = false;
            while (ParseName(t, j, end, dialect, out int next, out bool plain) is { } name)
            {
                any = true;
                Add(name, j, plain);
                j = next;
                if (j < end && t[j].IsPunctuation('*'))
                {
                    j++; // PostgreSQL "name *" (descendant tables)
                }

                if (j + 1 >= end || !t[j].IsPunctuation(','))
                {
                    break;
                }

                j++;
            }

            return any;
        }

        /// <summary>
        /// Every item of the list that starts at <paramref name="j"/>, right after its keyword or '('; the tables after a
        /// JOIN are found by the main scan. False when an item was not understood.
        /// </summary>
        private bool SourceList(int j, int depth)
        {
            while (j >= 0)
            {
                j = Source(j, target: false);
                if (j < 0)
                {
                    return false;
                }

                j = NextListItem(t, j, end, depth, dialect);
            }

            return true;
        }

        /// <summary>
        /// One source: a table, a function, a derived table (left to the main scan) or a join in parentheses. Returns the
        /// index after it (its alias and hints not included), or -1 when it is none of these.
        /// </summary>
        /// <param name="target">
        /// It is the table a write names. PostgreSQL opens it from the catalog, never from the WITH list ("WITH t AS (...)
        /// DELETE FROM t" deletes from the real table t), and Oracle takes no WITH there: never hidden by a CTE.
        /// </param>
        private int Source(int j, bool target)
        {
            if (WordAt(t, j, end, "LATERAL")
                && (dialect == DatabaseKind.PostgreSql || (dialect == DatabaseKind.Oracle && IsCall(j + 1))))
            {
                j++;
            }

            if (dialect == DatabaseKind.PostgreSql && WordAt(t, j, end, "ROWS") && WordAt(t, j + 1, end, "FROM") && IsCall(j + 2))
            {
                _functionFroms.Add(j + 1);
                return SqlTokenizer.SkipGroup(t, j + 2, end);
            }

            if (dialect == DatabaseKind.SqlServer)
            {
                while (j + 2 < end && t[j].IsPunctuation('{') && t[j + 1].IsWord("OJ"))
                {
                    j += 2; // {oj a LEFT OUTER JOIN b ON ...}
                }

                if (j + 2 < end && t[j].IsPunctuation(':') && t[j + 1].IsPunctuation(':'))
                {
                    j += 2; // ::fn_helpcollations()
                }
            }

            if (j >= end)
            {
                return -1;
            }

            if (t[j].IsPunctuation('('))
            {
                int close = SqlTokenizer.SkipGroup(t, j, end);
                return close < 0 || (!IsQueryStart(t, j + 1, close - 1, dialect) && !SourceList(j + 1, t[j].Depth + 1)) ? -1 : close;
            }

            if (t[j].Kind == TokenKind.Word && IsCall(j + 1) && TableFunction(j, out int after))
            {
                return after;
            }

            string? name = ParseName(t, j, end, dialect, out int next, out bool plain);
            if (name is null)
            {
                if (!t[j].IsIdentifier || !IsCall(j + 1))
                {
                    return -1;
                }

                name = NormalizeIdentifier(t[j], dialect); // PostgreSQL left(...), right(...)
                next = j + 1;
                plain = false;
            }

            if (target)
            {
                AddName(_names, _seen, name, dialect);
            }
            else if (!(plain && IsCall(next) && IsBuiltInTableFunction(name)))
            {
                Add(name, j, plain && !IsCall(next));
                if (dialect == DatabaseKind.Oracle && IsCall(next))
                {
                    FunctionArguments(next, plain);
                }
            }

            return next < end && dialect == DatabaseKind.PostgreSql && t[next].IsPunctuation('*') ? next + 1 : next;
        }

        private bool IsBuiltInTableFunction(string name) => dialect switch
        {
            DatabaseKind.Oracle => OracleTableFunctions.Contains(name),
            DatabaseKind.SqlServer => SqlServerTableFunctions.Contains(name.ToUpperInvariant()),
            _ => PostgreSqlFunctions.IsKnown(name),
        };

        /// <summary>
        /// Oracle FROM f(t, 10): a polymorphic function or a SQL macro reads the table it is given, so an argument that is
        /// a name is listed. Without arguments there is nothing the statement chooses.
        /// </summary>
        private void FunctionArguments(int open, bool plain)
        {
            int close = SqlTokenizer.SkipGroup(t, open, end) - 1;
            _runsCode |= plain && close > open + 1; // OracleFunctions knows the ones with a package or a schema
            for (int j = open + 1; j > 0 && j < close; j = NextArgument(j, close))
            {
                if (j + 2 < close && t[j].IsIdentifier && t[j + 1].IsPunctuation('=') && t[j + 2].IsPunctuation('>'))
                {
                    j += 3; // name => value
                }

                if (ParseName(t, j, close, dialect, out int next, out bool single) is { } name
                    && (next == close || t[next].IsPunctuation(',')))
                {
                    Add(name, j, single);
                }
            }
        }

        private int NextArgument(int j, int close)
        {
            int depth = t[close].Depth + 1;
            while (j < close && !(t[j].Depth == depth && t[j].IsPunctuation(',')))
            {
                j++;
            }

            return j + 1;
        }

        /// <summary>Built-in functions of a FROM clause that take the name of a table: that table is what they read.</summary>
        private bool TableFunction(int j, out int after)
        {
            int open = j + 1;
            after = SqlTokenizer.SkipGroup(t, open, end);
            string word = t[j].Upper;
            int argument;
            switch (dialect)
            {
                case DatabaseKind.Oracle when word == "TABLE":
                    return true; // TABLE(collection): the tables, if any, are in a query inside the parentheses

                case DatabaseKind.Oracle when word is "CONTAINERS" or "SHARDS" or "GRAPH_TABLE":
                case DatabaseKind.PostgreSql when word == "GRAPH_TABLE":
                case DatabaseKind.SqlServer when word is "CONTAINSTABLE" or "FREETEXTTABLE" or "SEMANTICKEYPHRASETABLE"
                    or "SEMANTICSIMILARITYTABLE" or "SEMANTICSIMILARITYDETAILSTABLE":
                    argument = open + 1;
                    break;

                case DatabaseKind.SqlServer when word == "CHANGETABLE":
                    argument = open + 2; // CHANGES t, ... or VERSION t, ...
                    break;

                case DatabaseKind.SqlServer when word is "PREDICT" or "VECTOR_SEARCH":
                    argument = open + 1;
                    while (argument < after && !(t[argument].Depth == t[open].Depth + 1 && t[argument].Kind == TokenKind.Word
                        && t[argument].Upper is "DATA" or "TABLE" && t[argument + 1].IsPunctuation('=')))
                    {
                        argument++;
                    }

                    argument += 2;
                    break;

                case DatabaseKind.SqlServer when RemoteFunctions.Contains(word):
                    // OPENDATASOURCE(...).db.schema.t names its table outside the parentheses.
                    if (after >= 0 && after < end && t[after].IsPunctuation('.')
                        && ParseName(t, after, end, dialect, out after) is { } remote)
                    {
                        AddName(_names, _seen, remote, dialect);
                    }

                    return true;

                default:
                    return false;
            }

            if (argument >= after || Source(argument, target: false) < 0)
            {
                after = -1;
            }

            return true;
        }

        private bool IsCall(int k) => k < end && t[k].IsPunctuation('(');
    }

    /// <summary>
    /// Normalizes an identifier token: quotes and brackets removed, Oracle unquoted names upper-cased, PostgreSQL
    /// unquoted names lower-cased (ASCII letters only, as the server folds them) and names cut at 63 bytes, SQL Server
    /// names without the blanks at their end, which the server ignores.
    /// </summary>
    public static string NormalizeIdentifier(Token token, DatabaseKind dialect)
    {
        string name = Unquote(token, dialect);
        return dialect switch
        {
            DatabaseKind.SqlServer => name.TrimEnd(' '),
            DatabaseKind.PostgreSql => Truncate(name),
            _ => name,
        };
    }

    /// <summary>PostgreSQL silently cuts a longer identifier at 63 bytes, between two characters.</summary>
    private static string Truncate(string name)
    {
        const int maxBytes = 63;
        if (name.Length <= maxBytes / 3)
        {
            return name;
        }

        int bytes = 0;
        int length = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes)
            {
                return name[..length];
            }

            length += rune.Utf16SequenceLength;
        }

        return name;
    }

    private static string Unquote(Token token, DatabaseKind dialect) => token.Kind switch
    {
        TokenKind.QuotedIdentifier when token.Value[0] == '`' => token.Value[1..^1].Replace("``", "`", StringComparison.Ordinal),
        TokenKind.QuotedIdentifier => token.Value[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal),
        TokenKind.BracketIdentifier => token.Value[1..^1].Replace("]]", "]", StringComparison.Ordinal),
        _ => dialect switch
        {
            DatabaseKind.Oracle => token.Value.ToUpperInvariant(),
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
    /// The '(' before <paramref name="k"/> opens a query, not a join in parentheses. SQL Server also takes a write with an
    /// OUTPUT clause as a source.
    /// </summary>
    private static bool IsQueryStart(IReadOnlyList<Token> t, int k, int end, DatabaseKind dialect) =>
        k < end && t[k].Kind == TokenKind.Word && t[k].Upper switch
        {
            "SELECT" or "WITH" => true,
            "VALUES" => k + 1 < end && t[k + 1].IsPunctuation('('),
            "TABLE" => dialect == DatabaseKind.PostgreSql,
            "INSERT" or "UPDATE" or "DELETE" or "MERGE" => dialect == DatabaseKind.SqlServer,
            _ => false,
        };

    /// <summary>
    /// Index of the first token of the next item of a list at <paramref name="depth"/> (just after its ','), or -1
    /// when the list ends first: a token at a lower depth, a ';', or a word that ends it (<see cref="EndsFromList"/>).
    /// </summary>
    private static int NextListItem(IReadOnlyList<Token> t, int j, int end, int depth, DatabaseKind dialect)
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

            if (token.Depth == depth && token.Kind == TokenKind.Word && EndsFromList(t, j, end, dialect))
            {
                return -1;
            }

            j++;
        }

        return -1;
    }

    /// <summary>
    /// The word at <paramref name="k"/> comes after a '.' or an AS, so it is a name. The AS of "b.as JOIN c" is itself a
    /// column in PostgreSQL, and says nothing about the word after it.
    /// </summary>
    private static bool IsName(IReadOnlyList<Token> t, int k) =>
        t[k - 1].IsPunctuation('.') || (t[k - 1].IsWord("AS") && !(k > 1 && t[k - 2].IsPunctuation('.')));

    private static bool EndsFromList(IReadOnlyList<Token> t, int j, int end, DatabaseKind dialect)
    {
        if (j > 0 && IsName(t, j))
        {
            return false; // a column ("ON a.order = 1" in PostgreSQL) or an alias
        }

        string word = t[j].Upper;
        string? next = j + 1 < end && t[j + 1].Kind == TokenKind.Word ? t[j + 1].Upper : null;
        if (FromListEnds.Contains(word))
        {
            return true;
        }

        switch (dialect)
        {
            case DatabaseKind.Oracle:
                return OracleFromListEnds.Contains(word)
                    || (word == "CONNECT" && next == "BY")
                    || (word == "START" && next == "WITH")
                    || (word == "FOR" && next == "UPDATE")
                    || IsWindowClause(t, j, end);

            case DatabaseKind.SqlServer:
                return (SqlServerFromListEnds.Contains(word) && !(word == "MERGE" && next == "JOIN")) // a MERGE JOIN b
                    || (word == "FOR" && next is "XML" or "JSON" or "BROWSE" or "UPDATE" or "READ")
                    || IsWindowClause(t, j, end);

            default:
                return PostgreSqlFromListEnds.Contains(word)
                    || (word == "FOR" && next is "UPDATE" or "SHARE" or "NO" or "KEY" or "READ")
                    || (word == "USING" && !(j + 1 < end && t[j + 1].IsPunctuation('('))); // DELETE ... USING list, not JOIN ... USING (cols)
        }
    }

    /// <summary>WINDOW w AS (...): the word alone may be an alias.</summary>
    private static bool IsWindowClause(IReadOnlyList<Token> t, int j, int end) =>
        t[j].Upper == "WINDOW" && j + 3 < end && t[j + 1].IsIdentifier && t[j + 2].IsWord("AS") && t[j + 3].IsPunctuation('(');

    /// <summary>
    /// The sources named by the FROM lists, JOINs and APPLYs at <paramref name="depth"/> from <paramref name="start"/>
    /// on, joins in parentheses included, with their aliases. <see cref="Source.Table"/> is null for a derived table, a
    /// function call or a rowset function, whose alias names no table.
    /// </summary>
    public static List<Source> SourcesAt(IReadOnlyList<Token> t, int start, int end, int depth, DatabaseKind dialect)
    {
        var sources = new List<Source>();
        AddJoinedSources(t, start, end, depth, dialect, sources);
        return sources;
    }

    private static void AddJoinedSources(
        IReadOnlyList<Token> t, int start, int end, int depth, DatabaseKind dialect, List<Source> sources)
    {
        for (int k = start; k < end; k++)
        {
            if (t[k].Depth != depth || t[k].Kind != TokenKind.Word)
            {
                continue;
            }

            if (t[k].Upper == "FROM")
            {
                if (k - 2 > start && t[k - 1].IsWord("DISTINCT")
                    && (t[k - 2].IsWord("IS") || (t[k - 2].IsWord("NOT") && t[k - 3].IsWord("IS"))))
                {
                    continue; // x IS [NOT] DISTINCT FROM y
                }

                AddListedSources(t, k + 1, end, depth, dialect, sources);
            }
            else if (t[k].Upper is "JOIN" or "APPLY")
            {
                AddSource(t, k + 1, end, dialect, sources);
            }
        }
    }

    private static void AddListedSources(
        IReadOnlyList<Token> t, int j, int end, int depth, DatabaseKind dialect, List<Source> sources)
    {
        while (j >= 0 && j < end)
        {
            j = NextListItem(t, AddSource(t, j, end, dialect, sources), end, depth, dialect);
        }
    }

    /// <summary>
    /// Adds one FROM source, its table (null when it is not a plain name) and its alias, or every source of a join in
    /// parentheses. Returns the index after it.
    /// </summary>
    private static int AddSource(IReadOnlyList<Token> t, int j, int end, DatabaseKind dialect, List<Source> sources)
    {
        int start = j;
        string? table = null;
        bool plain = false;
        if (j < end && t[j].IsPunctuation('('))
        {
            j = SqlTokenizer.SkipGroup(t, j, end);
            if (j > 0 && !IsQueryStart(t, start + 1, j - 1, dialect))
            {
                AddListedSources(t, start + 1, j - 1, t[start].Depth + 1, dialect, sources);
                AddJoinedSources(t, start + 1, j - 1, t[start].Depth + 1, dialect, sources);
                return j;
            }
        }
        else
        {
            table = ParseName(t, j, end, dialect, out int after, out plain);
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

        sources.Add(new Source(table, alias, start, plain));
        return j;
    }

    /// <summary>
    /// Parses a (possibly qualified) name starting at <paramref name="start"/>. Oracle database links
    /// ("name@link") are dropped; ONLY (name) gives the name. SQL Server lets parts be omitted: "db..t" is kept as
    /// written and "..t" is "t". Returns null when there is no name there, including TABLE(...) collection expressions.
    /// </summary>
    public static string? ParseName(IReadOnlyList<Token> t, int start, int end, DatabaseKind dialect, out int next) =>
        ParseName(t, start, end, dialect, out next, out _);

    /// <summary>As above.</summary>
    /// <param name="plain">
    /// The name is a single identifier, so it could be a CTE's. A qualified name never is, whatever its text: [a.b] and a.b
    /// read the same in the list.
    /// </param>
    public static string? ParseName(IReadOnlyList<Token> t, int start, int end, DatabaseKind dialect, out int next, out bool plain)
    {
        next = start;
        plain = false;
        bool only = false;
        if (WordAt(t, start, end, "ONLY") && start + 1 < end)
        {
            // Oracle ONLY (view). PostgreSQL ONLY t and ONLY (t): excludes the child tables.
            if (dialect is DatabaseKind.Oracle or DatabaseKind.PostgreSql && t[start + 1].IsPunctuation('('))
            {
                string? inner = ParseName(t, start + 2, end, dialect, out int close);
                if (inner is null || close >= end || !t[close].IsPunctuation(')'))
                {
                    return null;
                }

                next = close + 1;
                return inner;
            }

            if (dialect == DatabaseKind.PostgreSql)
            {
                only = true;
                start++;
            }
        }

        if (WordAt(t, start, end, "TABLE") && start + 1 < end && t[start + 1].IsPunctuation('('))
        {
            return null; // Oracle TABLE(collection): the tables are inside the parentheses
        }

        int j = start;
        while (dialect == DatabaseKind.SqlServer && j < end && j < start + 3 && t[j].IsPunctuation('.'))
        {
            j++;
        }

        if (j >= end || !t[j].IsIdentifier || (j == start && t[j].Kind == TokenKind.Word && IsReserved(t[j].Upper, dialect)))
        {
            return null;
        }

        var parts = new List<string> { NormalizeIdentifier(t[j], dialect) };
        bool qualified = j > start;
        j++;
        while (j < end && t[j].IsPunctuation('.'))
        {
            qualified = true;
            j++;
            while (dialect == DatabaseKind.SqlServer && j < end && t[j].IsPunctuation('.'))
            {
                parts.Add(string.Empty);
                j++;
            }

            if (j >= end || !t[j].IsIdentifier)
            {
                return null;
            }

            parts.Add(NormalizeIdentifier(t[j], dialect));
            j++;
        }

        if (dialect == DatabaseKind.Oracle && j + 1 < end && t[j].IsPunctuation('@') && t[j + 1].IsIdentifier)
        {
            qualified = true;
            j += 2;
        }

        if (dialect == DatabaseKind.SqlServer && !qualified && t[start].Kind == TokenKind.Word && RemoteFunctions.Contains(t[start].Upper))
        {
            return null;
        }

        next = j;
        plain = !qualified && !only;
        return string.Join('.', parts);
    }

    private static bool IsReserved(string word, DatabaseKind dialect) =>
        ReservedWords.Contains(word)
        && !(dialect switch
        {
            DatabaseKind.Oracle => OracleTableNames,
            DatabaseKind.SqlServer => SqlServerTableNames,
            _ => PostgreSqlTableNames,
        }).Contains(word);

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

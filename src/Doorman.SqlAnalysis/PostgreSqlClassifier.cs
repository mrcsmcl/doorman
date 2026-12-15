using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// PostgreSQL classification. Same shape as the Oracle and SQL Server rules, plus what PostgreSQL adds:
/// <list type="bullet">
/// <item>DO blocks are code, and so is any function call that is not a known built-in (<see cref="PostgreSqlFunctions"/>):
/// a SELECT that calls one becomes <see cref="StatementKind.Execute"/>, never a read.</item>
/// <item>A WITH query with INSERT/UPDATE/DELETE/MERGE in a CTE is code that also needs those permissions: the rows it
/// changes cannot be counted, so it is never a read and never a previewable write.</item>
/// <item>FOR UPDATE/SHARE and advisory-lock functions are row locking; SELECT ... INTO creates a table.</item>
/// <item>dblink calls and foreign-data DDL (servers, foreign tables, user mappings, subscriptions) reach another database.</item>
/// <item>COPY, SET (ROLE, SESSION AUTHORIZATION...), RESET, set_config and anything not recognized are refused.</item>
/// </list>
/// </summary>
internal static class PostgreSqlClassifier
{
    /// <summary>
    /// Reserved words (they cannot name a function unless quoted) that are syntax when a '(' follows them:
    /// "IN (", "EXISTS (", "FROM (", "AS (", "VALUES (", "ARRAY (", "ROW ("...
    /// </summary>
    private static readonly HashSet<string> SyntaxBeforeParen = new(StringComparer.Ordinal)
    {
        "ALL", "AND", "ANY", "ARRAY", "AS", "ASYMMETRIC", "BETWEEN", "CASE", "CHECK", "DISTINCT", "ELSE", "EXCEPT",
        "EXISTS", "FOR", "FROM", "GROUP", "HAVING", "IN", "INTERSECT", "INTO", "LATERAL", "LIMIT", "NOT", "OFFSET", "ON",
        "ONLY", "OR", "RETURNING", "ROW", "SELECT", "SOME", "SYMMETRIC", "THEN", "TO", "UNION", "USING", "VALUES",
        "VARIADIC", "WHEN", "WHERE", "WINDOW", "WITH",
    };

    /// <summary>Keywords that can come right before an expression; a word in this set is not a table name or alias.</summary>
    private static readonly HashSet<string> ExpressionKeywords = new(StringComparer.Ordinal)
    {
        "ALL", "AND", "ANY", "ARRAY", "AS", "ASYMMETRIC", "BETWEEN", "BY", "CASE", "COLLATE", "DEFAULT", "DISTINCT",
        "DO", "ELSE", "ESCAPE", "EXCEPT", "EXISTS", "FALSE", "FETCH", "FILTER", "FIRST", "FOR", "FROM", "GROUP",
        "HAVING", "ILIKE", "IN", "INTERSECT", "INTO", "IS", "ISNULL", "JOIN", "LATERAL", "LIKE", "LIMIT", "NEXT", "NOT",
        "NOTNULL", "NULL", "OFFSET", "ON", "ONLY", "OR", "ORDER", "OVER", "OVERLAPS", "RETURNING", "ROW", "SELECT",
        "SET", "SIMILAR", "SOME", "SYMMETRIC", "THEN", "TO", "TRUE", "UNION", "USING", "VALUES", "VARIADIC", "WHEN",
        "WHERE", "WINDOW", "WITH",
    };

    /// <summary>In DDL, a name after one of these is the object being defined or referenced, not a call.</summary>
    private static readonly HashSet<string> DefinitionWords = new(StringComparer.Ordinal)
    {
        "AGGREGATE", "DOMAIN", "EXISTS", "FUNCTION", "INDEX", "INTO", "KEY", "ON", "ONLY", "PROCEDURE", "REFERENCES",
        "ROUTINE", "SEQUENCE", "TABLE", "TRIGGER", "TYPE", "VIEW",
    };

    private static readonly HashSet<string> JoinQualifiers = new(StringComparer.Ordinal)
    {
        "LEFT", "RIGHT", "FULL", "INNER", "OUTER", "CROSS", "NATURAL",
    };

    public static ClassifiedStatement Classify(string text, IReadOnlyList<Token> t, Chunk chunk)
    {
        int first = chunk.FirstToken;
        int end = chunk.EndToken;
        var ctes = new HashSet<string>(StringComparer.Ordinal);
        var cteNames = new HashSet<int>();
        var extra = new HashSet<SqlPermission>();

        Verdict verdict = ClassifyHead(t, first, end, ctes, cteNames, extra);
        var kind = verdict.Kind;
        string? rejection = verdict.Rejection;
        bool isDdl = kind == StatementKind.Ddl;
        bool remote = false;
        bool locking = false;
        bool selectInto = false;

        if (rejection is null)
        {
            var calls = ScanCalls(t, first, end, cteNames, isDdl);
            remote = calls.Remote || (isDdl && IsForeignDataDdl(t, first, end));
            if (calls.Rejection is not null)
            {
                kind = StatementKind.Other;
                rejection = calls.Rejection;
            }
            else if (!isDdl)
            {
                selectInto = t[verdict.MainIndex].IsWord("SELECT") && HasSelectInto(t, verdict.MainIndex, end);
                locking = calls.AdvisoryLock || HasRowLocking(t, first, end);
                if (HasDoUpdate(t, first, end))
                {
                    extra.Add(SqlPermission.Update);
                }

                if (calls.Code)
                {
                    extra.Add(SqlPermission.ProceduralCode);
                    if (kind == StatementKind.Select)
                    {
                        kind = StatementKind.Execute;
                    }
                }
            }
        }

        var statement = new SqlStatement
        {
            Text = text,
            Kind = kind,
            HasRowLocking = locking,
            UsesRemoteObjects = remote,
            IsSelectInto = selectInto,
            ReferencedObjects = ReferenceCollector.Collect(
                t, first, end, DatabaseKind.PostgreSql, isDdl, isRename: false, ctes),
        };

        return new ClassifiedStatement(statement, rejection, rejection is null ? extra : null);
    }

    private static Verdict ClassifyHead(
        IReadOnlyList<Token> t, int first, int end, HashSet<string> ctes, HashSet<int> cteNames, HashSet<SqlPermission> extra)
    {
        var head = t[first];
        if (head.Kind != TokenKind.Word)
        {
            return Reject(t, first, end, transaction: false);
        }

        switch (head.Upper)
        {
            case "SELECT":
                return StatementClassifier.Accept(StatementKind.Select, first);

            case "WITH":
                return ClassifyWith(t, first, end, ctes, cteNames, extra);

            case "INSERT":
                return StatementClassifier.Accept(StatementKind.Insert, first);

            case "UPDATE":
                return StatementClassifier.Accept(StatementKind.Update, first);

            case "DELETE":
                return StatementClassifier.Accept(StatementKind.Delete, first);

            case "MERGE":
                return StatementClassifier.Accept(StatementKind.Merge, first);

            case "CREATE":
            case "DROP":
            case "TRUNCATE":
            case "GRANT":
            case "REVOKE":
            case "COMMENT":
            case "REFRESH":
            case "REASSIGN":
            case "IMPORT":
                return StatementClassifier.Accept(StatementKind.Ddl, first);

            case "ALTER":
                return WordAt(t, first + 1, end, "SYSTEM")
                    ? Reject(t, first, end, transaction: false)
                    : StatementClassifier.Accept(StatementKind.Ddl, first);

            case "DO":
                return StatementClassifier.Accept(StatementKind.ProceduralBlock, first);

            case "CALL":
                return StatementClassifier.Accept(StatementKind.Execute, first);

            case "BEGIN":
            case "START":
            case "COMMIT":
            case "END":
            case "ROLLBACK":
            case "ABORT":
            case "SAVEPOINT":
            case "RELEASE":
                return Reject(t, first, end, transaction: true);

            case "PREPARE":
                return Reject(t, first, end, transaction: WordAt(t, first + 1, end, "TRANSACTION"));

            case "SET":
                return Reject(
                    t,
                    first,
                    end,
                    transaction: WordAt(t, first + 1, end, "TRANSACTION")
                        || (WordAt(t, first + 1, end, "SESSION") && WordAt(t, first + 2, end, "CHARACTERISTICS")));

            default:
                // COPY, RESET, SHOW, EXPLAIN, LOCK, DECLARE/FETCH/MOVE/CLOSE, VACUUM, ANALYZE, LISTEN/NOTIFY, LOAD,
                // DISCARD, EXECUTE/DEALLOCATE, VALUES, TABLE... and everything else.
                return Reject(t, first, end, transaction: false);
        }
    }

    /// <summary>
    /// WITH [RECURSIVE] name [(cols)] AS [[NOT] MATERIALIZED] (body) [, ...] followed by SELECT, INSERT, UPDATE,
    /// DELETE or MERGE. A body that starts with INSERT/UPDATE/DELETE/MERGE (data-modifying WITH, also when nested)
    /// makes the statement code that needs every write permission it uses. SEARCH/CYCLE clauses are refused.
    /// </summary>
    private static Verdict ClassifyWith(
        IReadOnlyList<Token> t, int first, int end, HashSet<string> ctes, HashSet<int> cteNames, HashSet<SqlPermission> extra)
    {
        var writes = new HashSet<SqlPermission>();
        int main = ParseWith(t, first, end, ctes, cteNames, writes);
        if (main < 0 || t[main].Kind != TokenKind.Word)
        {
            return Reject(t, first, end, transaction: false);
        }

        bool writingCte = writes.Count > 0;

        StatementKind mainKind;
        switch (t[main].Upper)
        {
            case "SELECT":
                mainKind = StatementKind.Select;
                break;

            case "INSERT":
                mainKind = StatementKind.Insert;
                writes.Add(SqlPermission.Insert);
                break;

            case "UPDATE":
                mainKind = StatementKind.Update;
                writes.Add(SqlPermission.Update);
                break;

            case "DELETE":
                mainKind = StatementKind.Delete;
                writes.Add(SqlPermission.Delete);
                break;

            case "MERGE":
                mainKind = StatementKind.Merge;
                writes.Add(SqlPermission.Merge);
                break;

            default:
                return Reject(t, first, end, transaction: false);
        }

        if (!writingCte)
        {
            return StatementClassifier.Accept(mainKind, main);
        }

        extra.UnionWith(writes);
        return StatementClassifier.Accept(StatementKind.Execute, main);
    }

    /// <summary>
    /// Parses the CTE list that starts at the WITH at <paramref name="with"/> and returns the index of the main
    /// statement's first token, or -1 when the list is not understood. Adds the write permissions of
    /// data-modifying bodies (nested WITH bodies included) to <paramref name="writes"/>.
    /// </summary>
    private static int ParseWith(
        IReadOnlyList<Token> t, int with, int end, HashSet<string> ctes, HashSet<int> cteNames, HashSet<SqlPermission> writes)
    {
        int k = with + 1;
        if (WordAt(t, k, end, "RECURSIVE"))
        {
            k++;
        }

        while (true)
        {
            if (k >= end || !t[k].IsIdentifier)
            {
                return -1;
            }

            ctes.Add(ReferenceCollector.NormalizeIdentifier(t[k], DatabaseKind.PostgreSql));
            cteNames.Add(k);
            k++;

            if (k < end && t[k].IsPunctuation('('))
            {
                k = SqlTokenizer.SkipGroup(t, k, end);
                if (k < 0)
                {
                    return -1;
                }
            }

            if (!WordAt(t, k, end, "AS"))
            {
                return -1;
            }

            k++;
            if (WordAt(t, k, end, "NOT") && WordAt(t, k + 1, end, "MATERIALIZED"))
            {
                k += 2;
            }
            else if (WordAt(t, k, end, "MATERIALIZED"))
            {
                k++;
            }

            if (k >= end || !t[k].IsPunctuation('('))
            {
                return -1;
            }

            int close = SqlTokenizer.SkipGroup(t, k, end);
            int bodyStart = k + 1;
            int bodyEnd = close - 1;
            if (close < 0 || bodyStart >= bodyEnd)
            {
                return -1;
            }

            if (!ClassifyCteBody(t, bodyStart, bodyEnd, ctes, cteNames, writes))
            {
                return -1;
            }

            k = close;
            if (k < end && t[k].IsPunctuation(','))
            {
                k++;
                continue;
            }

            return k < end ? k : -1;
        }
    }

    /// <summary>Records the write permission of a data-modifying body; false for a body that is not a query.</summary>
    private static bool ClassifyCteBody(
        IReadOnlyList<Token> t, int start, int end, HashSet<string> ctes, HashSet<int> cteNames, HashSet<SqlPermission> writes)
    {
        var head = t[start];
        if (head.IsPunctuation('('))
        {
            return true;
        }

        if (head.Kind != TokenKind.Word)
        {
            return false;
        }

        switch (head.Upper)
        {
            case "SELECT":
            case "VALUES":
            case "TABLE":
                return true;

            case "INSERT":
                writes.Add(SqlPermission.Insert);
                return true;

            case "UPDATE":
                writes.Add(SqlPermission.Update);
                return true;

            case "DELETE":
                writes.Add(SqlPermission.Delete);
                return true;

            case "MERGE":
                writes.Add(SqlPermission.Merge);
                return true;

            case "WITH":
                int main = ParseWith(t, start, end, ctes, cteNames, writes);
                if (main < 0 || t[main].Kind != TokenKind.Word)
                {
                    return false;
                }

                return ClassifyCteBody(t, main, end, ctes, cteNames, writes);

            default:
                return false;
        }
    }

    /// <summary>What the function calls of a statement imply.</summary>
    private readonly record struct CallScan(bool Code, bool Remote, bool AdvisoryLock, string? Rejection);

    /// <summary>
    /// Finds every function call: a name (possibly schema-qualified, possibly quoted) followed by '('. A name is
    /// not a call when it is syntax (IN, EXISTS, VALUES...), a type after '::' or AS, a table after INTO, a CTE
    /// name, or (in DDL) the object being defined. Anything else that is not a known built-in is code.
    /// </summary>
    private static CallScan ScanCalls(IReadOnlyList<Token> t, int first, int end, HashSet<int> cteNames, bool isDdl)
    {
        bool code = false;
        bool remote = false;
        bool advisory = false;

        for (int k = first + 1; k < end; k++)
        {
            if (!t[k].IsPunctuation('('))
            {
                continue;
            }

            int w = k - 1;
            if (w < first || !(t[w].Kind is TokenKind.Word or TokenKind.QuotedIdentifier))
            {
                continue;
            }

            if (t[w].Kind == TokenKind.Word && IsSyntaxBeforeParen(t, w, first))
            {
                continue;
            }

            int s = w;
            while (s - 2 >= first && t[s - 1].IsPunctuation('.') && t[s - 2].IsIdentifier)
            {
                s -= 2;
            }

            if (cteNames.Contains(s) || IsNotACall(t, s, first, isDdl))
            {
                continue;
            }

            var parts = new List<string>();
            for (int p = s; p <= w; p += 2)
            {
                parts.Add(ReferenceCollector.NormalizeIdentifier(t[p], DatabaseKind.PostgreSql));
            }

            string name = parts[^1];
            if (name == "set_config")
            {
                return new CallScan(code, remote, advisory, "set_config is not supported.");
            }

            if (name.StartsWith("dblink", StringComparison.Ordinal))
            {
                remote = true;
            }

            if (name.StartsWith("pg_advisory", StringComparison.Ordinal)
                || name.StartsWith("pg_try_advisory", StringComparison.Ordinal))
            {
                advisory = true;
            }

            bool known = PostgreSqlFunctions.IsKnown(name)
                && (parts.Count == 1 || (parts.Count == 2 && parts[0] == "pg_catalog"));
            if (!known)
            {
                code = true;
            }
        }

        return new CallScan(code, remote, advisory, null);
    }

    /// <summary>Contextual keywords before '(' that are syntax only in their place: OVER (...) after a call, ORDER BY (...)...</summary>
    private static bool IsSyntaxBeforeParen(IReadOnlyList<Token> t, int w, int first)
    {
        string word = t[w].Upper;
        if (SyntaxBeforeParen.Contains(word))
        {
            return true;
        }

        Token? previous = w > first ? t[w - 1] : null;
        return word switch
        {
            "OVER" or "FILTER" or "REPEATABLE" => previous is { } p && p.IsPunctuation(')'),
            "BY" => previous is { } p && p.Kind == TokenKind.Word && p.Upper is "ORDER" or "GROUP" or "PARTITION",
            "SETS" => previous is { } p && p.IsWord("GROUPING"),
            "CONFLICT" => previous is { } p && p.IsWord("ON"),
            "MATERIALIZED" => previous is { } p && p.Kind == TokenKind.Word && p.Upper is "AS" or "NOT",
            "INSERT" => previous is { } p && p.IsWord("THEN"),
            "FIRST" or "NEXT" => previous is { } p && p.IsWord("FETCH"),
            "ZONE" => previous is { } p && p.IsWord("TIME"),
            "SET" => previous is { } p && (p.IsWord("UPDATE") || IsPlainName(p)),
            "COLUMNS" => previous is { } p && (p.Kind == TokenKind.Text || IsPlainName(p)),
            "JOIN" => previous is { } p
                && (p.IsPunctuation(')') || (p.Kind == TokenKind.Word && JoinQualifiers.Contains(p.Upper)) || IsPlainName(p)),
            _ => false,
        };
    }

    /// <summary>A table name or alias: a quoted identifier or a word that is not an expression keyword.</summary>
    private static bool IsPlainName(Token token) =>
        token.Kind == TokenKind.QuotedIdentifier
        || (token.Kind == TokenKind.Word && !ExpressionKeywords.Contains(token.Upper) && !JoinQualifiers.Contains(token.Upper));

    /// <summary>The name starting at <paramref name="s"/> is a type ("::numeric(10,2)", "AS varchar(10)"), an alias with column names ("AS t(a, b)"), an INSERT target ("INTO t (a, b)") or, in DDL, the object being defined.</summary>
    private static bool IsNotACall(IReadOnlyList<Token> t, int s, int first, bool isDdl)
    {
        if (s - 1 < first)
        {
            return false;
        }

        var previous = t[s - 1];
        if (previous.IsPunctuation(':') && s - 2 >= first && t[s - 2].IsPunctuation(':'))
        {
            return true;
        }

        if (previous.Kind != TokenKind.Word)
        {
            return false;
        }

        return previous.Upper is "AS" or "INTO" || (isDdl && DefinitionWords.Contains(previous.Upper));
    }

    /// <summary>FOR UPDATE, FOR NO KEY UPDATE, FOR SHARE or FOR KEY SHARE, at any depth.</summary>
    private static bool HasRowLocking(IReadOnlyList<Token> t, int first, int end)
    {
        for (int k = first; k < end; k++)
        {
            if (!t[k].IsWord("FOR"))
            {
                continue;
            }

            if (WordAt(t, k + 1, end, "UPDATE") || WordAt(t, k + 1, end, "SHARE")
                || (WordAt(t, k + 1, end, "NO") && WordAt(t, k + 2, end, "KEY"))
                || (WordAt(t, k + 1, end, "KEY") && WordAt(t, k + 2, end, "SHARE")))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>SELECT ... INTO new_table at the main statement's depth.</summary>
    private static bool HasSelectInto(IReadOnlyList<Token> t, int main, int end)
    {
        int depth = t[main].Depth;
        for (int k = main + 1; k < end; k++)
        {
            if (t[k].Depth == depth && t[k].IsWord("INTO"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>INSERT ... ON CONFLICT ... DO UPDATE also updates rows.</summary>
    private static bool HasDoUpdate(IReadOnlyList<Token> t, int first, int end)
    {
        for (int k = first; k + 1 < end; k++)
        {
            if (t[k].IsWord("DO") && t[k + 1].IsWord("UPDATE"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// DDL that sets up access to another database: foreign servers, foreign tables and data wrappers, user
    /// mappings, subscriptions, IMPORT FOREIGN SCHEMA, and the dblink / *_fdw extensions.
    /// </summary>
    private static bool IsForeignDataDdl(IReadOnlyList<Token> t, int first, int end)
    {
        if (t[first].IsWord("IMPORT"))
        {
            return true;
        }

        int k = first + 1;
        if (WordAt(t, k, end, "OR") && WordAt(t, k + 1, end, "REPLACE"))
        {
            k += 2;
        }

        if (k >= end || t[k].Kind != TokenKind.Word)
        {
            return false;
        }

        switch (t[k].Upper)
        {
            case "SERVER":
            case "FOREIGN":
            case "SUBSCRIPTION":
                return true;

            case "USER":
                return WordAt(t, k + 1, end, "MAPPING");

            case "EXTENSION":
                k++;
                while (WordAt(t, k, end, "IF") || WordAt(t, k, end, "NOT") || WordAt(t, k, end, "EXISTS"))
                {
                    k++;
                }

                if (k >= end || !t[k].IsIdentifier)
                {
                    return false;
                }

                string name = ReferenceCollector.NormalizeIdentifier(t[k], DatabaseKind.PostgreSql);
                return name == "dblink" || name.EndsWith("_fdw", StringComparison.Ordinal);

            default:
                return false;
        }
    }

    /// <summary>The refusal, naming the statement as PostgreSQL does: "SET ROLE", "SET SESSION AUTHORIZATION", "COPY"...</summary>
    private static Verdict Reject(IReadOnlyList<Token> t, int first, int end, bool transaction)
    {
        string keyword = Describe(t, first, end);
        return transaction
            ? new Verdict(StatementKind.TransactionControl, first, $"{keyword} is not allowed: Doorman controls transactions.")
            : new Verdict(StatementKind.Other, first, $"{keyword} is not supported.");
    }

    private static string Describe(IReadOnlyList<Token> t, int first, int end)
    {
        if (first >= end || t[first].Kind != TokenKind.Word)
        {
            return "Statement";
        }

        string keyword = t[first].Upper;
        if (keyword is "ALTER" or "SET" or "RESET" or "START" or "PREPARE" or "BEGIN"
            && first + 1 < end && t[first + 1].Kind == TokenKind.Word)
        {
            keyword += " " + t[first + 1].Upper;
            if (t[first + 1].Upper == "SESSION" && first + 2 < end && t[first + 2].Kind == TokenKind.Word)
            {
                keyword += " " + t[first + 2].Upper;
            }
        }

        return keyword;
    }

    private static bool WordAt(IReadOnlyList<Token> t, int k, int end, string upper) =>
        k >= 0 && k < end && k < t.Count && t[k].IsWord(upper);
}

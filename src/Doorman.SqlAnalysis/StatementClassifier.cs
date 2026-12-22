using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// A classified statement and, when it must be refused, the message for the AI. <paramref name="ExtraPermissions"/>
/// are needed on top of what the statement's kind and flags imply (data-modifying WITH, function calls).
/// </summary>
internal sealed record ClassifiedStatement(
    SqlStatement Statement, string? Rejection, IReadOnlyCollection<SqlPermission>? ExtraPermissions = null);

/// <summary>Kind of a statement, index of its main keyword, and the refusal message if it is not allowed.</summary>
internal readonly record struct Verdict(StatementKind Kind, int MainIndex, string? Rejection);

/// <summary>Classifies one statement by its first keyword and gathers the extra signals.</summary>
internal static class StatementClassifier
{
    private static readonly HashSet<string> LockHints = new(StringComparer.Ordinal)
    {
        "UPDLOCK", "XLOCK", "HOLDLOCK", "TABLOCKX", "PAGLOCK",
    };

    private static readonly HashSet<string> RemoteFunctions = new(StringComparer.Ordinal)
    {
        "OPENQUERY", "OPENROWSET", "OPENDATASOURCE",
    };

    /// <summary>Keywords that begin a statement when they appear after another statement without ';'.</summary>
    private static readonly HashSet<string> StatementStarters = new(StringComparer.Ordinal)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "EXEC", "EXECUTE", "CREATE", "DROP", "ALTER", "TRUNCATE",
        "GRANT", "REVOKE", "DENY", "DECLARE", "BEGIN", "IF", "WHILE", "PRINT", "THROW", "RAISERROR",
        "COMMIT", "ROLLBACK", "USE",
    };

    /// <summary>
    /// Reserved words that begin other statements. Checked only after a SELECT or a write, because DDL uses some of them
    /// (GRANT BACKUP DATABASE...). DBCC SHOW_STATISTICS, for one, returns values of a table that no FROM names.
    /// </summary>
    private static readonly HashSet<string> OtherStatementStarters = new(StringComparer.Ordinal)
    {
        "DBCC", "WAITFOR", "RECONFIGURE", "KILL", "SHUTDOWN", "BACKUP", "RESTORE", "BULK", "OPEN", "CLOSE", "DEALLOCATE",
        "CHECKPOINT", "READTEXT", "WRITETEXT", "UPDATETEXT", "SAVE", "REVERT", "SETUSER",
    };

    private static readonly HashSet<string> BoundaryExemptPredecessors = new(StringComparer.Ordinal)
    {
        "THEN", "ON", "FOR", "WITH",
    };

    private static readonly HashSet<string> ObjectTypes = new(StringComparer.Ordinal)
    {
        "TABLE", "VIEW", "INDEX", "PROCEDURE", "PROC", "FUNCTION", "TRIGGER", "SCHEMA", "DATABASE", "USER",
        "ROLE", "COLUMN", "SEQUENCE", "TYPE", "SYNONYM",
    };

    public static ClassifiedStatement Classify(string text, IReadOnlyList<Token> tokens, Chunk chunk, DatabaseKind dialect)
    {
        if (dialect == DatabaseKind.PostgreSql)
        {
            return PostgreSqlClassifier.Classify(text, tokens, chunk);
        }

        if (dialect == DatabaseKind.MySql)
        {
            return new MySqlClassifier(tokens, chunk).Classify(text);
        }

        int first = chunk.FirstToken;
        int end = chunk.EndToken;
        Verdict verdict = chunk.Kind == ChunkKind.Block
            ? ClassifyBlock(tokens, first)
            : ClassifyPlain(tokens, first, end, dialect);
        bool isDdl = verdict.Kind == StatementKind.Ddl;

        // A procedural block has many statements: there a name is always listed.
        var ctes = chunk.Kind == ChunkKind.Block ? CteScopes.None : CteScopes.Read(tokens, first, end, dialect, isDdl);
        if (verdict.Rejection is null && ctes.HasInlineCode)
        {
            verdict = new Verdict(StatementKind.Other, first, "WITH FUNCTION and WITH PROCEDURE are not supported.");
        }

        // T-SQL does not need ';' between statements, so a second statement can hide in a plain chunk.
        if (verdict.Rejection is null && chunk.Kind == ChunkKind.Plain && dialect == DatabaseKind.SqlServer
            && FindImplicitBoundary(tokens, first, end, verdict) is { } keyword)
        {
            verdict = new Verdict(StatementKind.Other, first, $"Missing ';' before {keyword}: separate the statements with ';'.");
        }

        // SQL Server: the written table is read from the main keyword (INSERT without INTO, TOP (n), aliases...).
        WriteTarget? target = null;
        Cte? targetCte = null;
        if (verdict.Rejection is null && dialect == DatabaseKind.SqlServer
            && verdict.Kind is StatementKind.Insert or StatementKind.Update or StatementKind.Delete or StatementKind.Merge)
        {
            var found = SqlServerWriteTarget.Find(tokens, verdict.MainIndex, end, verdict.Kind);
            targetCte = found is { Name: { } name, Plain: true } ? ctes.Find(name, found.Index) : null;
            if (!found.Found || (targetCte is not null && !ReadsTable(tokens, targetCte, ctes, [])))
            {
                verdict = UnknownTarget(verdict.Kind, first);
            }
            else
            {
                target = found;
            }
        }

        bool isSelect = verdict.Kind == StatementKind.Select;
        bool isSelectInto = isSelect && dialect == DatabaseKind.SqlServer && HasSelectInto(tokens, verdict.MainIndex, end);
        bool isRename = tokens[first].IsWord("RENAME");

        var references = ReferenceCollector.Collect(tokens, first, end, dialect, isDdl, isRename, ctes, target?.Keywords);
        if (verdict.Rejection is null && references.Unreadable)
        {
            verdict = UnknownSource(first);
        }

        // A write to a CTE writes the tables under it, already listed.
        var objects = targetCte is null ? WithTarget(references.Names, target?.Name) : references.Names;
        if (dialect == DatabaseKind.SqlServer && verdict.Kind == StatementKind.ProceduralBlock)
        {
            AddBlockWriteTargets(tokens, first, end, objects);
        }

        HashSet<SqlPermission>? extra = null;
        if (dialect == DatabaseKind.SqlServer && verdict.Rejection is null && !isDdl && verdict.Kind != StatementKind.ProceduralBlock)
        {
            verdict = AddNestedWrites(tokens, first, end, verdict, objects, out extra);
        }

        // Same rule as PostgreSQL: what the functions run is out of sight, so a SELECT that calls them is not a read.
        if (verdict.Rejection is null && !isDdl && chunk.Kind == ChunkKind.Plain
            && (references.RunsCode || (dialect == DatabaseKind.Oracle
                ? OracleFunctions.CallsCode(tokens, first, end)
                : SqlServerFunctions.CallsCode(tokens, first, end))))
        {
            extra ??= [];
            extra.Add(SqlPermission.ProceduralCode);
            if (isSelect)
            {
                verdict = verdict with { Kind = StatementKind.Execute };
            }
        }

        var statement = new SqlStatement
        {
            Text = text,
            Kind = verdict.Kind,
            HasRowLocking = HasRowLocking(tokens, first, end, dialect),
            UsesRemoteObjects = UsesRemoteObjects(tokens, first, end, dialect),
            IsSelectInto = isSelectInto,
            ReferencedObjects = objects,
        };

        return new ClassifiedStatement(statement, verdict.Rejection, extra);
    }

    /// <summary>
    /// SQL Server INSERT ... SELECT ... FROM (DELETE t OUTPUT ...) d also runs the inner write. Its table is listed, and the
    /// statement is code that needs both permissions, as a PostgreSQL WITH that writes: the rows the inner write changes are
    /// not in the count of the statement.
    /// </summary>
    private static Verdict AddNestedWrites(
        IReadOnlyList<Token> t, int first, int end, Verdict verdict, List<string> objects, out HashSet<SqlPermission>? extra)
    {
        extra = null;
        for (int k = first + 1; k < end; k++)
        {
            if (!t[k - 1].IsPunctuation('(') || WriteKind(t[k]) is not { } kind || WordAt(t, k + 1, end, "JOIN")) // OPTION (MERGE JOIN)
            {
                continue;
            }

            var target = SqlServerWriteTarget.Find(t, k, SqlTokenizer.SkipGroup(t, k - 1, end) - 1, kind);
            if (!target.Found)
            {
                return UnknownTarget(kind, first);
            }

            if (target.Name is { } name)
            {
                ReferenceCollector.AddName(objects, new HashSet<string>(objects, StringComparer.OrdinalIgnoreCase), name, DatabaseKind.SqlServer);
            }

            extra ??= [];
            extra.Add(WritePermission(kind));
        }

        if (extra is null)
        {
            return verdict;
        }

        if (verdict.Kind is StatementKind.Insert or StatementKind.Update or StatementKind.Delete or StatementKind.Merge)
        {
            extra.Add(WritePermission(verdict.Kind));
        }

        return verdict with { Kind = StatementKind.Execute };
    }

    private static StatementKind? WriteKind(Token token) => token.Kind != TokenKind.Word ? null : token.Upper switch
    {
        "INSERT" => StatementKind.Insert,
        "UPDATE" => StatementKind.Update,
        "DELETE" => StatementKind.Delete,
        "MERGE" => StatementKind.Merge,
        _ => null,
    };

    private static SqlPermission WritePermission(StatementKind kind) => kind switch
    {
        StatementKind.Insert => SqlPermission.Insert,
        StatementKind.Update => SqlPermission.Update,
        StatementKind.Delete => SqlPermission.Delete,
        _ => SqlPermission.Merge,
    };

    /// <summary>
    /// A SQL Server procedural batch (IF ... INSERT T ..., DECLARE ...; UPDATE TOP (5) T ...) also lists the target of each
    /// write inside it, as a plain statement would. Only adds names; a write it cannot read is left to the ProceduralCode
    /// permission that every batch needs (dynamic SQL is out of reach anyway).
    /// </summary>
    private static void AddBlockWriteTargets(IReadOnlyList<Token> t, int first, int end, List<string> objects)
    {
        var seen = new HashSet<string>(objects, StringComparer.OrdinalIgnoreCase);
        for (int k = first; k < end; k++)
        {
            var kind = WriteKind(t[k]);
            if (kind is null || (k > first && BoundaryExemptPredecessors.Contains(t[k - 1].Upper)))
            {
                continue;
            }

            var target = SqlServerWriteTarget.Find(t, k, end, kind.Value);
            if (target is { Found: true, Name: { } name })
            {
                ReferenceCollector.AddName(objects, seen, name, DatabaseKind.SqlServer);
            }
        }
    }

    /// <summary>
    /// Whether a SQL Server CTE reads a table, itself or through the other CTEs it names (each one once). A write whose
    /// target is a CTE that reads none (WITH c AS (SELECT 1 AS x) UPDATE c ...) has no real table to check, and is refused.
    /// </summary>
    private static bool ReadsTable(IReadOnlyList<Token> t, Cte cte, CteScopes ctes, HashSet<Cte> visited)
    {
        if (!visited.Add(cte))
        {
            return false;
        }

        var references = ReferenceCollector.Collect(t, cte.BodyStart, cte.BodyEnd, DatabaseKind.SqlServer, false, false, ctes);
        return references.Names.Count > 0 || references.Ctes.Any(inner => ReadsTable(t, inner, ctes, visited));
    }

    /// <summary>The refusal for a FROM the reader could not follow: a table in it could be missing from the list.</summary>
    internal static Verdict UnknownSource(int first) =>
        new(StatementKind.Other, first, "Could not determine every table in the FROM clause: write it in a simpler form.");

    /// <summary>The refusal for a write whose target could not be read: it must never count as touching less.</summary>
    internal static Verdict UnknownTarget(StatementKind kind, int first) =>
        new(StatementKind.Other, first, $"Could not determine the table that {kind.ToString().ToUpperInvariant()} writes: name the table directly.");

    /// <summary>The write target first, then the other objects.</summary>
    private static List<string> WithTarget(List<string> objects, string? target)
    {
        if (target is null)
        {
            return objects;
        }

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReferenceCollector.AddName(names, seen, target, DatabaseKind.SqlServer);
        names.AddRange(objects.Where(seen.Add));
        return names;
    }

    /// <summary>
    /// Finds a depth-0 keyword that starts a new statement without a ';' before it (SQL Server only).
    /// Keywords right after THEN, ON, FOR or WITH are clauses, not statements; the main keyword is skipped.
    /// Returns the keyword, or null when there is none.
    /// </summary>
    private static string? FindImplicitBoundary(IReadOnlyList<Token> t, int first, int end, Verdict verdict)
    {
        int main = verdict.MainIndex;
        bool isSelect = verdict.Kind == StatementKind.Select;
        bool isQueryOrWrite = isSelect
            || verdict.Kind is StatementKind.Insert or StatementKind.Update or StatementKind.Delete or StatementKind.Merge;
        bool headIsAlter = t[first].IsWord("ALTER");
        for (int k = first + 1; k < end; k++)
        {
            var token = t[k];
            if (k == main || token.Depth != 0 || token.Kind != TokenKind.Word
                || !(StatementStarters.Contains(token.Upper)
                    || (isQueryOrWrite && OtherStatementStarters.Contains(token.Upper))
                    || (isSelect && token.Upper == "SET")))
            {
                continue;
            }

            var previous = t[k - 1];
            if (BoundaryExemptPredecessors.Contains(previous.Upper))
            {
                continue;
            }

            if (token.Upper == "DROP" && headIsAlter)
            {
                continue; // ALTER TABLE ... DROP COLUMN
            }

            if (token.Upper == "IF" && ObjectTypes.Contains(previous.Upper))
            {
                continue; // DROP TABLE IF EXISTS
            }

            return token.Upper;
        }

        return null;
    }

    /// <summary>A PL/SQL block or SQL Server procedural batch. Oracle CREATE blocks are DDL.</summary>
    private static Verdict ClassifyBlock(IReadOnlyList<Token> t, int first)
    {
        return t[first].IsWord("CREATE")
            ? new Verdict(StatementKind.Ddl, first, null)
            : new Verdict(StatementKind.ProceduralBlock, first, null);
    }

    private static Verdict ClassifyPlain(IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect)
    {
        var head = t[first];
        if (head.Kind != TokenKind.Word)
        {
            return Reject(t, first, end, transaction: false);
        }

        switch (head.Upper)
        {
            case "SELECT":
                return Accept(StatementKind.Select, first);

            case "WITH":
                return ClassifyWith(t, first, end);

            case "INSERT":
                return Accept(StatementKind.Insert, first);

            case "UPDATE":
                return dialect == DatabaseKind.SqlServer && WordAt(t, first + 1, end, "STATISTICS")
                    ? new Verdict(StatementKind.Other, first, "UPDATE STATISTICS is not supported.")
                    : Accept(StatementKind.Update, first);

            case "DELETE":
                return Accept(StatementKind.Delete, first);

            case "MERGE":
                return Accept(StatementKind.Merge, first);

            case "CREATE":
            case "DROP":
            case "TRUNCATE":
            case "RENAME":
            case "GRANT":
            case "REVOKE":
            case "COMMENT":
                return Accept(StatementKind.Ddl, first);

            case "ALTER":
                return WordAt(t, first + 1, end, "SESSION") || WordAt(t, first + 1, end, "SYSTEM")
                    ? Reject(t, first, end, transaction: false)
                    : Accept(StatementKind.Ddl, first);

            case "BEGIN":
                return WordAt(t, first + 1, end, "TRAN") || WordAt(t, first + 1, end, "TRANSACTION")
                    ? Reject(t, first, end, transaction: true)
                    : Accept(StatementKind.ProceduralBlock, first);

            case "DECLARE":
                return Accept(StatementKind.ProceduralBlock, first);

            case "EXEC":
            case "EXECUTE":
            case "CALL":
                return Accept(StatementKind.Execute, first);

            case "COMMIT":
            case "ROLLBACK":
            case "SAVEPOINT":
                return Reject(t, first, end, transaction: true);

            case "SAVE":
                return WordAt(t, first + 1, end, "TRAN") || WordAt(t, first + 1, end, "TRANSACTION")
                    ? Reject(t, first, end, transaction: true)
                    : Reject(t, first, end, transaction: false);

            case "SET":
                return WordAt(t, first + 1, end, "TRANSACTION")
                    ? Reject(t, first, end, transaction: true)
                    : Reject(t, first, end, transaction: false);

            default:
                return Reject(t, first, end, transaction: false);
        }
    }

    /// <summary>WITH name [(cols)] AS (...) [, ...] followed by the main statement.</summary>
    private static Verdict ClassifyWith(IReadOnlyList<Token> t, int first, int end)
    {
        int k = first + 1;
        if (WordAt(t, k, end, "RECURSIVE"))
        {
            k++;
        }

        while (true)
        {
            if (k >= end || !t[k].IsIdentifier)
            {
                return Reject(t, first, end, transaction: false);
            }

            k++;

            if (k < end && t[k].IsPunctuation('('))
            {
                k = SqlTokenizer.SkipGroup(t, k, end);
                if (k < 0)
                {
                    return Reject(t, first, end, transaction: false);
                }
            }

            if (!WordAt(t, k, end, "AS") || k + 1 >= end || !t[k + 1].IsPunctuation('('))
            {
                return Reject(t, first, end, transaction: false);
            }

            k = SqlTokenizer.SkipGroup(t, k + 1, end);
            if (k < 0)
            {
                return Reject(t, first, end, transaction: false);
            }

            if (k < end && t[k].IsPunctuation(','))
            {
                k++;
                continue;
            }

            break;
        }

        if (k >= end || t[k].Kind != TokenKind.Word)
        {
            return Reject(t, first, end, transaction: false);
        }

        return t[k].Upper switch
        {
            "SELECT" => Accept(StatementKind.Select, k),
            "INSERT" => Accept(StatementKind.Insert, k),
            "UPDATE" => Accept(StatementKind.Update, k),
            "DELETE" => Accept(StatementKind.Delete, k),
            "MERGE" => Accept(StatementKind.Merge, k),
            _ => Reject(t, first, end, transaction: false),
        };
    }

    /// <summary>SQL Server SELECT ... INTO at the main statement's depth.</summary>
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

    /// <summary>Oracle FOR UPDATE (any depth, to be conservative) or SQL Server locking table hints.</summary>
    private static bool HasRowLocking(IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect)
    {
        for (int k = first; k < end; k++)
        {
            if (dialect == DatabaseKind.Oracle)
            {
                if (t[k].IsWord("FOR") && WordAt(t, k + 1, end, "UPDATE"))
                {
                    return true;
                }
            }
            else if (t[k].Kind == TokenKind.Word && LockHints.Contains(t[k].Upper))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Oracle "name@link"; SQL Server four-part names and OPENQUERY / OPENROWSET / OPENDATASOURCE.</summary>
    private static bool UsesRemoteObjects(IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect)
    {
        if (dialect == DatabaseKind.Oracle)
        {
            for (int k = first + 1; k < end - 1; k++)
            {
                if (t[k].IsPunctuation('@') && t[k - 1].IsIdentifier && t[k + 1].IsIdentifier)
                {
                    return true;
                }
            }

            return false;
        }

        for (int k = first; k < end; k++)
        {
            if (t[k].Kind == TokenKind.Word && RemoteFunctions.Contains(t[k].Upper))
            {
                return true;
            }

            if (!t[k].IsIdentifier || (k > first && t[k - 1].IsPunctuation('.')))
            {
                continue;
            }

            // Parts may be omitted (srv.db..t, srv...t): the dots tell.
            int dots = 0;
            for (int j = k + 1; j < end && (t[j].IsPunctuation('.') || (t[j].IsIdentifier && t[j - 1].IsPunctuation('.'))); j++)
            {
                dots += t[j].IsPunctuation('.') ? 1 : 0;
            }

            if (dots >= 3)
            {
                return true;
            }
        }

        return false;
    }

    internal static Verdict Accept(StatementKind kind, int mainIndex) => new(kind, mainIndex, null);

    internal static Verdict Reject(IReadOnlyList<Token> t, int first, int end, bool transaction)
    {
        string keyword = Describe(t, first, end);
        return transaction
            ? new Verdict(StatementKind.TransactionControl, first, $"{keyword} is not allowed: Doorman controls transactions.")
            : new Verdict(StatementKind.Other, first, $"{keyword} is not supported.");
    }

    /// <summary>The keyword shown to the AI, e.g. "COMMIT", "ALTER SESSION" or "SET TRANSACTION".</summary>
    private static string Describe(IReadOnlyList<Token> t, int first, int end)
    {
        if (first >= end || t[first].Kind != TokenKind.Word)
        {
            return "Statement";
        }

        string keyword = t[first].Upper;
        if ((keyword is "ALTER" or "SAVE" or "BEGIN" or "SET" or "LOCK") && first + 1 < end && t[first + 1].Kind == TokenKind.Word)
        {
            keyword += " " + t[first + 1].Upper;
        }

        return keyword;
    }

    private static bool WordAt(IReadOnlyList<Token> t, int k, int end, string upper) =>
        k >= 0 && k < end && k < t.Count && t[k].IsWord(upper);
}

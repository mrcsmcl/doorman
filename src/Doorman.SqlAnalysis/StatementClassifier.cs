using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// A classified statement and, when it must be refused, the message for the AI. <paramref name="ExtraPermissions"/>
/// are needed on top of what the statement's kind and flags imply (PostgreSQL: data-modifying WITH, function calls).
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
        var ctes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cteBodies = new Dictionary<string, (int Start, int End)>(StringComparer.OrdinalIgnoreCase);

        Verdict verdict = chunk.Kind == ChunkKind.Block
            ? ClassifyBlock(tokens, first)
            : ClassifyPlain(tokens, first, end, dialect, ctes, cteBodies);

        // T-SQL does not need ';' between statements, so a second statement can hide in a plain chunk.
        if (verdict.Rejection is null && chunk.Kind == ChunkKind.Plain && dialect == DatabaseKind.SqlServer
            && FindImplicitBoundary(tokens, first, end, verdict.MainIndex) is { } keyword)
        {
            verdict = new Verdict(StatementKind.Other, first, $"Missing ';' before {keyword}: separate the statements with ';'.");
        }

        // SQL Server: the written table is read from the main keyword (INSERT without INTO, TOP (n), aliases...).
        WriteTarget? target = null;
        if (verdict.Rejection is null && dialect == DatabaseKind.SqlServer
            && verdict.Kind is StatementKind.Insert or StatementKind.Update or StatementKind.Delete or StatementKind.Merge)
        {
            target = SqlServerWriteTarget.Find(tokens, verdict.MainIndex, end, verdict.Kind);
            if (!target.Value.Found
                || (target.Value.Name is { } name && ctes.Contains(name) && TablesUnderCte(tokens, name, cteBodies, []).Count == 0))
            {
                verdict = UnknownTarget(verdict.Kind, first);
                target = null;
            }
        }

        bool isSelect = verdict.Kind == StatementKind.Select;
        bool isSelectInto = isSelect && dialect == DatabaseKind.SqlServer && HasSelectInto(tokens, verdict.MainIndex, end);
        bool isDdl = verdict.Kind == StatementKind.Ddl;
        bool isRename = tokens[first].IsWord("RENAME");

        var objects = WithTarget(
            ReferenceCollector.Collect(tokens, first, end, dialect, isDdl, isRename, ctes, target?.Keywords),
            target?.Name,
            ctes);
        if (dialect == DatabaseKind.SqlServer && verdict.Kind == StatementKind.ProceduralBlock)
        {
            AddBlockWriteTargets(tokens, first, end, objects);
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

        return new ClassifiedStatement(statement, verdict.Rejection);
    }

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
            var kind = t[k].Kind != TokenKind.Word ? (StatementKind?)null : t[k].Upper switch
            {
                "INSERT" => StatementKind.Insert,
                "UPDATE" => StatementKind.Update,
                "DELETE" => StatementKind.Delete,
                "MERGE" => StatementKind.Merge,
                _ => null,
            };
            if (kind is null || (k > first && BoundaryExemptPredecessors.Contains(t[k - 1].Upper)))
            {
                continue;
            }

            var target = SqlServerWriteTarget.Find(t, k, end, kind.Value);
            if (target is { Found: true, Name: { } name } && seen.Add(name))
            {
                objects.Add(name);
            }
        }
    }

    /// <summary>
    /// The tables a SQL Server CTE reads, through the other CTEs it names (each one once). A write whose target is a CTE
    /// with none (WITH c AS (SELECT 1 AS x) UPDATE c ...) has no real table to check, and is refused.
    /// </summary>
    private static List<string> TablesUnderCte(
        IReadOnlyList<Token> t, string cte, Dictionary<string, (int Start, int End)> bodies, HashSet<string> visited)
    {
        var tables = new List<string>();
        if (!visited.Add(cte) || !bodies.TryGetValue(cte, out var body))
        {
            return tables;
        }

        var noCtes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ReferenceCollector.Collect(t, body.Start, body.End, DatabaseKind.SqlServer, false, false, noCtes))
        {
            if (bodies.ContainsKey(name))
            {
                tables.AddRange(TablesUnderCte(t, name, bodies, visited));
            }
            else
            {
                tables.Add(name);
            }
        }

        return tables;
    }

    /// <summary>The refusal for a write whose target could not be read: it must never count as touching less.</summary>
    internal static Verdict UnknownTarget(StatementKind kind, int first) =>
        new(StatementKind.Other, first, $"Could not determine the table that {kind.ToString().ToUpperInvariant()} writes: name the table directly.");

    /// <summary>The write target first (unless it is a CTE, whose tables are already listed), then the other objects.</summary>
    private static List<string> WithTarget(List<string> objects, string? target, HashSet<string> ctes)
    {
        if (target is null || ctes.Contains(target))
        {
            return objects;
        }

        objects.RemoveAll(name => string.Equals(name, target, StringComparison.OrdinalIgnoreCase));
        objects.Insert(0, target);
        return objects;
    }

    /// <summary>
    /// Finds a depth-0 keyword that starts a new statement without a ';' before it (SQL Server only).
    /// Keywords right after THEN, ON, FOR or WITH are clauses, not statements; the main keyword is skipped.
    /// Returns the keyword, or null when there is none.
    /// </summary>
    private static string? FindImplicitBoundary(IReadOnlyList<Token> t, int first, int end, int main)
    {
        bool headIsAlter = t[first].IsWord("ALTER");
        for (int k = first + 1; k < end; k++)
        {
            var token = t[k];
            if (k == main || token.Depth != 0 || token.Kind != TokenKind.Word || !StatementStarters.Contains(token.Upper))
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

    private static Verdict ClassifyPlain(
        IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect, HashSet<string> ctes, Dictionary<string, (int Start, int End)> cteBodies)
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
                return ClassifyWith(t, first, end, dialect, ctes, cteBodies);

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
    private static Verdict ClassifyWith(
        IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect, HashSet<string> ctes, Dictionary<string, (int Start, int End)> cteBodies)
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

            string cte = ReferenceCollector.NormalizeIdentifier(t[k], dialect);
            ctes.Add(cte);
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

            int open = k + 1;
            k = SqlTokenizer.SkipGroup(t, open, end);
            if (k < 0)
            {
                return Reject(t, first, end, transaction: false);
            }

            cteBodies[cte] = (open + 1, k - 1);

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

            int parts = 1;
            int j = k;
            while (j + 2 < end && t[j + 1].IsPunctuation('.') && t[j + 2].IsIdentifier)
            {
                parts++;
                j += 2;
            }

            if (parts >= 4)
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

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

        int first = chunk.FirstToken;
        int end = chunk.EndToken;
        var ctes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Verdict verdict = chunk.Kind == ChunkKind.Block
            ? ClassifyBlock(tokens, first)
            : ClassifyPlain(tokens, first, end, dialect, ctes);

        // T-SQL does not need ';' between statements, so a second statement can hide in a plain chunk.
        if (verdict.Rejection is null && chunk.Kind == ChunkKind.Plain && dialect == DatabaseKind.SqlServer
            && FindImplicitBoundary(tokens, first, end, verdict.MainIndex) is { } keyword)
        {
            verdict = new Verdict(StatementKind.Other, first, $"Missing ';' before {keyword}: separate the statements with ';'.");
        }

        bool isSelect = verdict.Kind == StatementKind.Select;
        bool isSelectInto = isSelect && dialect == DatabaseKind.SqlServer && HasSelectInto(tokens, verdict.MainIndex, end);
        bool isDdl = verdict.Kind == StatementKind.Ddl;
        bool isRename = tokens[first].IsWord("RENAME");

        var statement = new SqlStatement
        {
            Text = text,
            Kind = verdict.Kind,
            HasRowLocking = HasRowLocking(tokens, first, end, dialect),
            UsesRemoteObjects = UsesRemoteObjects(tokens, first, end, dialect),
            IsSelectInto = isSelectInto,
            ReferencedObjects = ReferenceCollector.Collect(tokens, first, end, dialect, isDdl, isRename, ctes),
        };

        return new ClassifiedStatement(statement, verdict.Rejection);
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

    private static Verdict ClassifyPlain(IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect, HashSet<string> ctes)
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
                return ClassifyWith(t, first, end, dialect, ctes);

            case "INSERT":
                return Accept(StatementKind.Insert, first);

            case "UPDATE":
                return Accept(StatementKind.Update, first);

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
    private static Verdict ClassifyWith(IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect, HashSet<string> ctes)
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

            ctes.Add(ReferenceCollector.NormalizeIdentifier(t[k], dialect));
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

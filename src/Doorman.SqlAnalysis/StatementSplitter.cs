using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>Whether a chunk is a plain statement or a whole procedural block.</summary>
internal enum ChunkKind
{
    Plain,
    Block,
}

/// <summary>
/// A piece of SQL found by the splitter: tokens [FirstToken, EndToken) and the original text
/// [TextStart, TextEnd) it came from (comments kept, terminators excluded).
/// </summary>
internal readonly record struct Chunk(int FirstToken, int EndToken, int TextStart, int TextEnd, ChunkKind Kind)
{
    public bool IsEmpty => EndToken <= FirstToken;
}

/// <summary>
/// Separates statements: ';' at depth 0, Oracle '/' lines and blocks, SQL Server GO batches. PostgreSQL has only
/// ';' (code bodies are dollar-quoted strings, so their ';' are inside one token), and so does MySQL.
/// </summary>
internal static class StatementSplitter
{
    private static readonly HashSet<string> ProceduralBatchWords = new(StringComparer.Ordinal)
    {
        "DECLARE", "IF", "WHILE", "PRINT", "THROW", "RAISERROR",
    };

    public static List<Chunk> Split(string sql, IReadOnlyList<Token> tokens, DatabaseKind dialect) => dialect switch
    {
        DatabaseKind.Oracle => SplitOracle(sql, tokens),
        DatabaseKind.PostgreSql or DatabaseKind.MySql => SplitOnSemicolons(sql, tokens),
        _ => SplitSqlServer(sql, tokens),
    };

    /// <summary>Plain statements separated by ';' at depth 0.</summary>
    private static List<Chunk> SplitOnSemicolons(string sql, IReadOnlyList<Token> t)
    {
        var chunks = new List<Chunk>();
        int first = 0;
        int textStart = 0;
        for (int k = 0; k < t.Count; k++)
        {
            if (t[k].Kind == TokenKind.Semicolon && t[k].Depth == 0)
            {
                chunks.Add(new Chunk(first, k, textStart, t[k].Start, ChunkKind.Plain));
                textStart = t[k].End;
                first = k + 1;
            }
        }

        chunks.Add(new Chunk(first, t.Count, textStart, sql.Length, ChunkKind.Plain));
        return chunks;
    }

    private static List<Chunk> SplitOracle(string sql, IReadOnlyList<Token> t)
    {
        var chunks = new List<Chunk>();
        int n = t.Count;
        int first = 0;
        int textStart = 0;
        int i = 0;

        while (i < n)
        {
            if (i == first && IsOracleBlockStart(t, i))
            {
                // A PL/SQL block runs to a line holding only '/', or to the end of the input.
                int j = i;
                while (j < n && !IsSlashLine(sql, t, j))
                {
                    j++;
                }

                chunks.Add(new Chunk(first, j, textStart, j < n ? t[j].Start : sql.Length, ChunkKind.Block));
                if (j >= n)
                {
                    return chunks;
                }

                textStart = t[j].End;
                first = j + 1;
                i = j + 1;
                continue;
            }

            if (IsSlashLine(sql, t, i))
            {
                chunks.Add(new Chunk(first, i, textStart, t[i].Start, ChunkKind.Plain));
                textStart = t[i].End;
                first = i + 1;
            }
            else if (t[i].Kind == TokenKind.Semicolon && t[i].Depth == 0)
            {
                chunks.Add(new Chunk(first, i, textStart, t[i].Start, ChunkKind.Plain));
                textStart = t[i].End;
                first = i + 1;
            }

            i++;
        }

        if (first < n)
        {
            chunks.Add(new Chunk(first, n, textStart, sql.Length, ChunkKind.Plain));
        }

        return chunks;
    }

    private static List<Chunk> SplitSqlServer(string sql, IReadOnlyList<Token> t)
    {
        var chunks = new List<Chunk>();
        int n = t.Count;
        int batchFirst = 0;
        int batchText = 0;

        while (true)
        {
            int j = batchFirst;
            while (j < n && !IsGoLine(sql, t, j))
            {
                j++;
            }

            int textEnd = j < n ? t[j].Start : sql.Length;
            AddBatch(t, chunks, batchFirst, j, batchText, textEnd);
            if (j >= n)
            {
                break;
            }

            batchText = t[j].End;
            batchFirst = j + 1;
        }

        return chunks;
    }

    private static void AddBatch(IReadOnlyList<Token> t, List<Chunk> chunks, int first, int end, int textStart, int textEnd)
    {
        if (first >= end)
        {
            return;
        }

        if (IsProceduralBatch(t, first, end))
        {
            chunks.Add(new Chunk(first, end, textStart, textEnd, ChunkKind.Block));
            return;
        }

        int stmtFirst = first;
        int stmtText = textStart;
        for (int k = first; k < end; k++)
        {
            if (t[k].Kind == TokenKind.Semicolon && t[k].Depth == 0)
            {
                chunks.Add(new Chunk(stmtFirst, k, stmtText, t[k].Start, ChunkKind.Plain));
                stmtText = t[k].End;
                stmtFirst = k + 1;
            }
        }

        chunks.Add(new Chunk(stmtFirst, end, stmtText, textEnd, ChunkKind.Plain));
    }

    /// <summary>A SQL Server batch that is procedural: DECLARE, IF, WHILE, PRINT, THROW, RAISERROR, BEGIN (not a transaction), BEGIN TRY, or a top-level SET @.</summary>
    private static bool IsProceduralBatch(IReadOnlyList<Token> t, int first, int end)
    {
        var head = t[first];
        if (head.Kind == TokenKind.Word && ProceduralBatchWords.Contains(head.Upper))
        {
            return true;
        }

        if (head.IsWord("BEGIN") && !WordAt(t, first + 1, end, "TRAN") && !WordAt(t, first + 1, end, "TRANSACTION"))
        {
            return true;
        }

        for (int k = first; k + 1 < end; k++)
        {
            if (t[k].IsWord("SET") && t[k].Depth == 0 && t[k + 1].Kind == TokenKind.Word && t[k + 1].Value.StartsWith('@'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Oracle: CREATE [OR REPLACE] [EDITIONABLE|NONEDITIONABLE] PROCEDURE|FUNCTION|PACKAGE|TRIGGER|TYPE, BEGIN or DECLARE.</summary>
    private static bool IsOracleBlockStart(IReadOnlyList<Token> t, int i)
    {
        if (WordAt(t, i, int.MaxValue, "BEGIN") || WordAt(t, i, int.MaxValue, "DECLARE"))
        {
            return true;
        }

        if (!WordAt(t, i, int.MaxValue, "CREATE"))
        {
            return false;
        }

        int k = i + 1;
        if (WordAt(t, k, int.MaxValue, "OR"))
        {
            k += 2;
        }

        if (WordAt(t, k, int.MaxValue, "EDITIONABLE") || WordAt(t, k, int.MaxValue, "NONEDITIONABLE"))
        {
            k++;
        }

        return WordAt(t, k, int.MaxValue, "PROCEDURE")
            || WordAt(t, k, int.MaxValue, "FUNCTION")
            || WordAt(t, k, int.MaxValue, "PACKAGE")
            || WordAt(t, k, int.MaxValue, "TRIGGER")
            || WordAt(t, k, int.MaxValue, "TYPE");
    }

    internal static bool IsSlashLine(string sql, IReadOnlyList<Token> t, int i) =>
        t[i].IsPunctuation('/') && IsAloneOnLine(sql, t[i]);

    internal static bool IsGoLine(string sql, IReadOnlyList<Token> t, int i) =>
        t[i].IsWord("GO") && IsAloneOnLine(sql, t[i]);

    /// <summary>True when the token is the only thing on its line (only blanks around it).</summary>
    private static bool IsAloneOnLine(string sql, Token token)
    {
        int before = token.Start - 1;
        while (before >= 0 && (sql[before] == ' ' || sql[before] == '\t'))
        {
            before--;
        }

        bool startOk = before < 0 || sql[before] == '\n' || sql[before] == '\r';

        int after = token.End;
        while (after < sql.Length && (sql[after] == ' ' || sql[after] == '\t'))
        {
            after++;
        }

        bool endOk = after >= sql.Length || sql[after] == '\n' || sql[after] == '\r';
        return startOk && endOk;
    }

    private static bool WordAt(IReadOnlyList<Token> t, int k, int end, string upper) =>
        k >= 0 && k < end && k < t.Count && t[k].IsWord(upper);
}

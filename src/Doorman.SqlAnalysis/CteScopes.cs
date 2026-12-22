using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// One common table expression: its body [<see cref="BodyStart"/>, <see cref="BodyEnd"/>) and where its name stands for it,
/// [<see cref="From"/>, <see cref="To"/>). A recursive one is also visible to itself from <see cref="SelfFrom"/> on.
/// </summary>
internal sealed record Cte(string Name, int BodyStart, int BodyEnd, int From, int To, int SelfFrom)
{
    public bool IsVisibleAt(int index) => (index >= From && index < To) || (index >= SelfFrom && index < BodyEnd);
}

/// <summary>
/// The CTE names of one statement and where each one hides a table. Outside that range the same name is the real table, so
/// a CTE counts only where the server is known to use it; anywhere else the name is listed as a table:
/// <list type="bullet">
/// <item>From the end of its body to the end of the query it belongs to (the enclosing parentheses or the statement).</item>
/// <item>PostgreSQL WITH RECURSIVE: in every body of its list. Without RECURSIVE a body that names itself reads the table.</item>
/// <item>SQL Server and Oracle: in its own body only after a UNION ALL there (Oracle: and with a column list).</item>
/// </list>
/// Names are normalized and compared exactly; a schema-qualified name is never a CTE (the caller checks that).
/// </summary>
internal sealed class CteScopes
{
    public static readonly CteScopes None = new();

    private readonly Dictionary<string, List<Cte>> _byName = new(StringComparer.Ordinal);

    private CteScopes()
    {
    }

    /// <summary>Oracle WITH FUNCTION / WITH PROCEDURE inside the statement: code that the analysis does not follow.</summary>
    public bool HasInlineCode { get; private set; }

    /// <summary>The CTE that <paramref name="name"/> means at token <paramref name="index"/>, or null for a table.</summary>
    public Cte? Find(string name, int index) =>
        _byName.TryGetValue(name, out var list) ? list.FindLast(cte => cte.IsVisibleAt(index)) : null;

    /// <summary>
    /// Reads every WITH list that starts a query: at the head of the statement, right after a '(', after AS in DDL
    /// (CREATE VIEW v AS WITH ...) and after the target of an INSERT. A list found elsewhere, or a part of one that is not
    /// understood, hides nothing.
    /// </summary>
    public static CteScopes Read(IReadOnlyList<Token> t, int first, int end, DatabaseKind dialect, bool isDdl)
    {
        var scopes = new CteScopes();
        bool insert = t[first].IsWord("INSERT") && dialect != DatabaseKind.SqlServer;
        for (int k = first; k < end; k++)
        {
            if (t[k].IsWord("WITH")
                && (k == first || t[k - 1].IsPunctuation('(') || (isDdl && t[k - 1].IsWord("AS"))
                    || (insert && t[k].Depth == t[first].Depth)))
            {
                scopes.ReadList(t, k, end, dialect, ofInsertQuery: insert && k > first && t[k].Depth == t[first].Depth);
            }
        }

        return scopes;
    }

    private void ReadList(IReadOnlyList<Token> t, int with, int end, DatabaseKind dialect, bool ofInsertQuery)
    {
        int k = with + 1;
        if (dialect == DatabaseKind.Oracle && k + 1 < end && t[k].Kind == TokenKind.Word
            && t[k].Upper is "FUNCTION" or "PROCEDURE" && t[k + 1].IsIdentifier && !t[k + 1].IsWord("AS"))
        {
            HasInlineCode = true;
            return;
        }

        bool recursive = dialect == DatabaseKind.PostgreSql && k < end && t[k].IsWord("RECURSIVE");
        if (recursive)
        {
            k++;
        }

        int listStart = k;
        var found = new List<(string Name, int Start, int End, int SelfFrom)>();
        while (k < end && t[k].IsIdentifier)
        {
            string name = ReferenceCollector.NormalizeIdentifier(t[k], dialect);
            k++;
            bool hasColumns = k < end && t[k].IsPunctuation('(');
            if (hasColumns)
            {
                k = SqlTokenizer.SkipGroup(t, k, end);
            }

            if (k < 0 || k >= end || !t[k].IsWord("AS"))
            {
                break;
            }

            k++;
            if (dialect == DatabaseKind.PostgreSql)
            {
                k += k < end && t[k].IsWord("NOT") ? 1 : 0;
                k += k < end && t[k].IsWord("MATERIALIZED") ? 1 : 0;
            }

            int close = k < end && t[k].IsPunctuation('(') ? SqlTokenizer.SkipGroup(t, k, end) : -1;
            if (close < 0)
            {
                break;
            }

            int selfFrom = dialect == DatabaseKind.PostgreSql || (dialect == DatabaseKind.Oracle && !hasColumns)
                ? int.MaxValue
                : UnionAll(t, k + 1, close - 1);
            found.Add((name, k + 1, close - 1, selfFrom));
            k = close;
            if (k >= end || !t[k].IsPunctuation(','))
            {
                break;
            }

            k++;
        }

        if (found.Count == 0)
        {
            return;
        }

        int to = ScopeEnd(t, found[^1].End + 1, end, t[with].Depth, dialect, ofInsertQuery);
        foreach (var (name, start, bodyEnd, selfFrom) in found)
        {
            if (!_byName.TryGetValue(name, out var list))
            {
                _byName[name] = list = [];
            }

            list.Add(new Cte(name, start, bodyEnd, recursive ? listStart : bodyEnd, to, selfFrom));
        }
    }

    /// <summary>The first UNION ALL at the level of a body, after which it may name itself; int.MaxValue when none.</summary>
    private static int UnionAll(IReadOnlyList<Token> t, int start, int end)
    {
        for (int k = start; k + 1 < end; k++)
        {
            if (t[k].Depth == t[start].Depth && t[k].IsWord("UNION") && t[k + 1].IsWord("ALL"))
            {
                return k;
            }
        }

        return int.MaxValue;
    }

    /// <summary>Words that a subquery in parentheses can follow in T-SQL.</summary>
    private static readonly HashSet<string> BeforeSubquery = new(StringComparer.Ordinal)
    {
        "ALL", "AND", "ANY", "APPLY", "BETWEEN", "BY", "CASE", "DISTINCT", "ELSE", "ESCAPE", "EXCEPT", "EXISTS", "FROM",
        "HAVING", "IN", "INTERSECT", "JOIN", "LIKE", "NOT", "OFFSET", "ON", "OR", "PERCENT", "SELECT", "SOME", "THEN", "TIES",
        "TOP", "UNION", "USING", "WHEN", "WHERE", "FETCH", "FIRST", "NEXT",
    };

    /// <summary>
    /// Where the query that starts at <paramref name="main"/> ends: the enclosing ')' or a ';'. T-SQL needs no ';', so there
    /// a SELECT, in parentheses or not, that does not continue the query starts another statement. The one that an INSERT
    /// reads is part of it. The WITH of the query an INSERT reads (INSERT INTO t WITH ...) does not reach the clauses of the
    /// INSERT itself: RETURNING and ON CONFLICT.
    /// </summary>
    private static int ScopeEnd(IReadOnlyList<Token> t, int main, int end, int depth, DatabaseKind dialect, bool ofInsertQuery)
    {
        bool insert = main < end && t[main].IsWord("INSERT");
        for (int k = main; k < end; k++)
        {
            if (t[k].Depth < depth || (t[k].Depth == depth && t[k].Kind == TokenKind.Semicolon))
            {
                return k;
            }

            if (ofInsertQuery && t[k].Depth == depth
                && (t[k].IsWord("RETURNING") || (t[k].IsWord("CONFLICT") && t[k - 1].IsWord("ON"))))
            {
                return k;
            }

            if (dialect != DatabaseKind.SqlServer || t[k].Depth != depth || k == main)
            {
                continue;
            }

            bool parenthesized = t[k].IsPunctuation('(') && k + 1 < end && t[k + 1].IsWord("SELECT");
            if (t[k].IsWord("VALUES"))
            {
                insert = false;
            }
            else if (t[k].IsWord("SELECT") || parenthesized)
            {
                if (insert)
                {
                    insert = false;
                }
                else if (!Continues(t[k - 1], parenthesized))
                {
                    return k;
                }
            }
        }

        return end;
    }

    private static bool Continues(Token previous, bool parenthesized) => previous.Kind switch
    {
        TokenKind.Word when parenthesized => BeforeSubquery.Contains(previous.Upper),
        TokenKind.Word => previous.Upper is "UNION" or "ALL" or "EXCEPT" or "INTERSECT",
        TokenKind.Punctuation => parenthesized && !previous.IsPunctuation(')'),
        _ => false,
    };
}

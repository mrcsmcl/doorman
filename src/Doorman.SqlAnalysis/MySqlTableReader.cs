using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>One source of a MySQL table list: its table (null for a derived table or JSON_TABLE), its alias and where it starts.</summary>
internal readonly record struct MySqlSource(string? Table, string? Alias, int Index);

/// <summary>
/// Strict reader of MySQL table lists (FROM, JOIN, UPDATE, DELETE ... USING). Every place where a table can stand must be
/// understood: a method that returns -1 found something it does not know, and the statement is refused, because a table
/// missing from the list would escape the blocked tables and the allowed schemas.
/// </summary>
internal sealed class MySqlTableReader(IReadOnlyList<Token> t)
{
    /// <summary>Reserved words that can follow a table and its alias.</summary>
    private static readonly HashSet<string> Followers = new(StringComparer.Ordinal)
    {
        "JOIN", "STRAIGHT_JOIN", "INNER", "CROSS", "LEFT", "RIGHT", "NATURAL", "ON", "USING", "USE", "IGNORE", "FORCE",
        "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "UNION", "INTO", "SET", "PROCEDURE", "FOR", "LOCK", "WITH",
    };

    /// <summary>Reserved words that end a list at its own level.</summary>
    private static readonly HashSet<string> Ends = new(StringComparer.Ordinal)
    {
        "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "UNION", "INTO", "SET", "PROCEDURE", "WITH",
    };

    /// <summary>JOIN and STRAIGHT_JOIN tokens read as part of a list; any other one is refused by the classifier.</summary>
    public HashSet<int> Joins { get; } = [];

    /// <summary>Indexes of a '(' that opens a column list, not the arguments of a call.</summary>
    public HashSet<int> ColumnLists { get; } = [];

    /// <summary>
    /// The upper-case word at <paramref name="k"/> when it can be a keyword: unquoted, and not part of "t.word" or
    /// "@word". Null otherwise.
    /// </summary>
    public string? Keyword(int k, int end)
    {
        if (k < 0 || k >= end || t[k].Kind != TokenKind.Word)
        {
            return null;
        }

        bool attached = k > 0 && t[k - 1].End == t[k].Start && (t[k - 1].IsPunctuation('.') || t[k - 1].IsPunctuation('@'));
        return attached ? null : t[k].Upper;
    }

    public bool IsQueryStart(int k, int end) => Keyword(k, end) is "SELECT" or "WITH" or "TABLE" or "VALUES";

    /// <summary>
    /// Reads the list that starts at <paramref name="k"/> and adds its sources. Returns the index of the first token after
    /// it, or -1. Subqueries inside it are left to the caller, which visits every FROM.
    /// </summary>
    public int ReadList(int k, int end, List<MySqlSource> sources)
    {
        if (k >= end)
        {
            return -1;
        }

        int depth = t[k].Depth;
        while (true)
        {
            k = ReadSource(k, end, sources);
            if (k < 0)
            {
                return -1;
            }

            bool more = false;
            while (k < end && t[k].Depth >= depth)
            {
                if (t[k].IsPunctuation('('))
                {
                    k = SqlTokenizer.SkipGroup(t, k, end);
                    if (k < 0)
                    {
                        return -1;
                    }

                    continue;
                }

                if (t[k].IsPunctuation(','))
                {
                    more = true;
                    break;
                }

                string? word = Keyword(k, end);
                if (word is "JOIN" or "STRAIGHT_JOIN")
                {
                    Joins.Add(k);
                    more = true;
                    break;
                }

                if (word is null)
                {
                    k++;
                    continue;
                }

                if (Ends.Contains(word) || (word == "ON" && IsOnDuplicate(k, end)) || IsContextualEnd(k, end))
                {
                    return k;
                }

                if (word == "FOR")
                {
                    k = SkipHintScope(k, end);
                    if (k < 0)
                    {
                        return -1;
                    }

                    continue;
                }

                if (word is "SELECT" or "WINDOW" or "EXCEPT" or "INTERSECT" or "LOCK" or "RETURNING"
                    || (word == "USING" && !(k + 1 < end && t[k + 1].IsPunctuation('('))))
                {
                    return -1;
                }

                k++;
            }

            if (!more)
            {
                return k;
            }

            k++;
        }
    }

    /// <summary>
    /// One source: a table with its partitions and alias, a parenthesized list, a derived table or JSON_TABLE. What comes
    /// next must be something that can follow a table. Returns the index after it, or -1.
    /// </summary>
    public int ReadSource(int k, int end, List<MySqlSource> sources)
    {
        int start = k;
        string? table = null;
        bool derived = true;
        if (Keyword(k, end) == "LATERAL")
        {
            k++;
            if (k + 1 >= end || !t[k].IsPunctuation('(') || !IsQueryStart(k + 1, end))
            {
                return -1;
            }
        }

        if (k < end && t[k].IsPunctuation('('))
        {
            int close = SqlTokenizer.SkipGroup(t, k, end);
            if (close < 0)
            {
                return -1;
            }

            if (!IsQueryStart(k + 1, close - 1))
            {
                // (a, b), (a JOIN b ...) or ((SELECT ...) UNION (SELECT ...)).
                int after = ReadList(k + 1, close - 1, sources);
                if (after < 0
                    || (after < close - 1 && Keyword(after, end) is not ("UNION" or "EXCEPT" or "INTERSECT" or "ORDER" or "LIMIT")))
                {
                    return -1;
                }
            }

            k = close;
        }
        else if (Keyword(k, end) == "JSON_TABLE" && k + 1 < end && t[k + 1].IsPunctuation('('))
        {
            k = SqlTokenizer.SkipGroup(t, k + 1, end);
        }
        else
        {
            bool dual = Keyword(k, end) == "DUAL";
            table = ReadName(k, end, out k);
            if (table is null || (k < end && t[k].IsPunctuation('(')))
            {
                return -1;
            }

            derived = false;
            if (dual && string.Equals(table, "DUAL", StringComparison.OrdinalIgnoreCase))
            {
                table = null;
            }

            k = SkipPartition(k, end);
        }

        if (k < 0)
        {
            return -1;
        }

        string? alias = null;
        if (Keyword(k, end) == "AS")
        {
            k++;
            if (k >= end || !t[k].IsIdentifier)
            {
                return -1;
            }

            alias = ReferenceCollector.NormalizeIdentifier(t[k++], DatabaseKind.MySql);
        }
        else if (k < end && t[k].IsIdentifier && !CanFollow(k, end))
        {
            alias = ReferenceCollector.NormalizeIdentifier(t[k++], DatabaseKind.MySql);
        }

        if (derived && alias is not null && k < end && t[k].IsPunctuation('('))
        {
            ColumnLists.Add(k);
            k = SqlTokenizer.SkipGroup(t, k, end);
        }
        else if (!derived)
        {
            k = SkipPartition(k, end);
        }

        if (k < 0 || (k < end && !t[k].IsPunctuation(',') && !t[k].IsPunctuation(')') && !CanFollow(k, end)))
        {
            return -1;
        }

        sources.Add(new MySqlSource(table, alias, start));
        return k;
    }

    /// <summary>
    /// "name" or "db.name" at <paramref name="k"/>, quotes removed; null when there is none, when it has three
    /// parts, or when a quoted part has a dot in it (it would read as another schema).
    /// </summary>
    public string? ReadName(int k, int end, out int next)
    {
        next = k;
        if (k >= end || !t[k].IsIdentifier)
        {
            return null;
        }

        string name = ReferenceCollector.NormalizeIdentifier(t[k], DatabaseKind.MySql);
        if (name.Contains('.'))
        {
            return null;
        }

        next = k + 1;
        if (next + 1 < end && t[next].IsPunctuation('.') && t[next + 1].IsIdentifier)
        {
            string table = ReferenceCollector.NormalizeIdentifier(t[next + 1], DatabaseKind.MySql);
            name += "." + table;
            next += 2;
            if (table.Contains('.') || (next + 1 < end && t[next].IsPunctuation('.') && t[next + 1].IsIdentifier))
            {
                return null;
            }
        }

        return name;
    }

    public bool IsOnDuplicate(int k, int end) => Keyword(k + 1, end) == "DUPLICATE" && Keyword(k + 2, end) == "KEY";

    /// <summary>PARTITION (p0, p1) after a table; -1 when the word is there without its list.</summary>
    public int SkipPartition(int k, int end)
    {
        if (Keyword(k, end) != "PARTITION")
        {
            return k;
        }

        return k + 1 < end && t[k + 1].IsPunctuation('(') ? SqlTokenizer.SkipGroup(t, k + 1, end) : -1;
    }

    private bool CanFollow(int k, int end) =>
        Keyword(k, end) is { } word
        && (IsContextualEnd(k, end) || (Followers.Contains(word) && word is not ("FOR" or "LOCK")));

    /// <summary>
    /// Clauses whose first word was not always reserved, and so could be an alias in an older server: they count only when
    /// what follows is theirs.
    /// </summary>
    private bool IsContextualEnd(int k, int end)
    {
        string? next = Keyword(k + 1, end);
        return Keyword(k, end) switch
        {
            "FOR" => next is "UPDATE" or "SHARE" && Keyword(k - 1, end) is not ("INDEX" or "KEY"),
            "LOCK" => next == "IN",
            "EXCEPT" or "INTERSECT" => next is "SELECT" or "ALL" or "DISTINCT" or "TABLE" or "VALUES"
                || (k + 1 < end && t[k + 1].IsPunctuation('(')),
            "WINDOW" => k + 1 < end && t[k + 1].IsIdentifier && Keyword(k + 2, end) == "AS",
            _ => false,
        };
    }

    /// <summary>USE INDEX FOR JOIN | ORDER BY | GROUP BY (...): returns the index of its '('; -1 for any other FOR.</summary>
    private int SkipHintScope(int k, int end)
    {
        if (Keyword(k - 1, end) is not ("INDEX" or "KEY"))
        {
            return -1;
        }

        int open = Keyword(k + 1, end) == "JOIN" ? k + 2
            : Keyword(k + 1, end) is "ORDER" or "GROUP" && Keyword(k + 2, end) == "BY" ? k + 3
            : -1;
        if (open < 0 || open >= end || !t[open].IsPunctuation('('))
        {
            return -1;
        }

        if (open == k + 2)
        {
            Joins.Add(k + 1);
        }

        return open;
    }
}

using Doorman.Core;

namespace Doorman.SqlAnalysis.Completion;

/// <summary>Something read in a FROM clause, or written by an INSERT, UPDATE, DELETE or MERGE.</summary>
internal sealed class ScopeSource
{
    /// <summary>The written name, one string per part; empty for a derived table.</summary>
    public IReadOnlyList<string> Parts { get; init; } = [];

    /// <summary>The name as written, quotes included.</summary>
    public string Written { get; init; } = "";

    public string? Alias { get; set; }

    /// <summary>The alias as written, quotes included.</summary>
    public string? WrittenAlias { get; set; }

    /// <summary>Names given after the alias: t (a, b).</summary>
    public IReadOnlyList<Token>? ColumnNames { get; set; }

    /// <summary>Text range of the name.</summary>
    public int Start { get; init; }

    public int End { get; init; }

    /// <summary>First token of the source.</summary>
    public int FirstToken { get; init; }

    /// <summary>Token just after the source, alias included.</summary>
    public int EndToken { get; set; }

    /// <summary>Another server or database (four or three parts, @link).</summary>
    public bool IsRemote { get; init; }

    public bool IsFunction { get; init; }

    /// <summary>The table an INSERT or MERGE writes to.</summary>
    public bool IsTarget { get; init; }

    /// <summary>PIVOT and UNPIVOT change the columns of what they are applied to.</summary>
    public bool IsPivot { get; init; }

    /// <summary>Tokens inside the parentheses of a derived table; -1 when it is not one.</summary>
    public int BodyFirst { get; init; } = -1;

    public int BodyEnd { get; init; } = -1;

    public bool IsDerived => BodyFirst >= 0;

    /// <summary>What qualifies its columns: the alias, or the last part of the name.</summary>
    public string? Qualifier => Alias ?? (Parts.Count > 0 ? Parts[^1] : null);

    public string? WrittenQualifier => WrittenAlias ?? (Parts.Count > 0 ? Written[(LastDot(Written) + 1)..] : null);

    private static int LastDot(string written)
    {
        // The dot that separates the last part: not one inside quotes.
        var close = '\0';
        var last = -1;
        for (var i = 0; i < written.Length; i++)
        {
            if (close != '\0')
            {
                close = written[i] == close ? '\0' : close;
            }
            else if (written[i] is '"' or '`' or '[')
            {
                close = written[i] == '[' ? ']' : written[i];
            }
            else if (written[i] == '.')
            {
                last = i;
            }
        }

        return last;
    }
}

/// <summary>A CTE of a WITH: its name, its declared columns and the tokens of its body.</summary>
internal sealed record ScopeCte(string Name, string Written, int NameToken, IReadOnlyList<Token>? ColumnNames, int BodyFirst, int BodyEnd);

/// <summary>Tokens [First, End) between one pair of parentheses (or a whole statement), all at <paramref name="Depth"/>.</summary>
internal readonly record struct Region(int First, int End, int Depth);

/// <summary>
/// Finds statements, query blocks and their sources in tokens that may be incomplete. It only looks at the shape of the text:
/// nothing here knows the database.
/// </summary>
internal sealed class ScopeReader
{
    private static readonly HashSet<string> SetOperators = new(StringComparer.Ordinal) { "UNION", "INTERSECT", "EXCEPT", "MINUS" };

    private static readonly HashSet<string> Verbs = new(StringComparer.Ordinal) { "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE" };

    /// <summary>Words that may come after a source and are not its alias.</summary>
    private static readonly HashSet<string> NotAlias = new(StringComparer.Ordinal)
    {
        "SELECT", "FROM", "WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL", "APPLY", "ON", "USING",
        "WITH", "GROUP", "ORDER", "HAVING", "UNION", "INTERSECT", "EXCEPT", "MINUS", "SET", "VALUES", "WHEN", "THEN", "FOR",
        "INTO", "UPDATE", "DELETE", "INSERT", "MERGE", "AS", "AND", "OR", "NOT", "NULL", "CONNECT", "START", "PIVOT", "UNPIVOT",
        "TABLESAMPLE", "SAMPLE", "OFFSET", "FETCH", "LIMIT", "LATERAL", "IF", "EXISTS", "RETURNING", "RETURN", "OUTPUT", "OPTION",
        "WINDOW", "DEFAULT", "PARTITION", "SUBPARTITION", "VERSIONS", "END", "ELSE", "LOOP", "BEGIN", "GO", "LOG", "OVERRIDING",
        "EXEC", "EXECUTE", "QUALIFY", "ADD", "DROP", "ALTER", "MODIFY", "RENAME", "CASCADE", "DO",
    };

    /// <summary>MySQL: more words that may come after a source: index hints, STRAIGHT_JOIN and locks.</summary>
    private static readonly HashSet<string> MySqlNotAlias = new(StringComparer.Ordinal)
    {
        "USE", "FORCE", "IGNORE", "LOCK", "STRAIGHT_JOIN", "PROCEDURE",
    };

    private static readonly HashSet<string> EndsFrom = new(StringComparer.Ordinal)
    {
        "SELECT", "WHERE", "GROUP", "ORDER", "HAVING", "CONNECT", "START", "SET", "VALUES", "LIMIT", "FETCH", "OFFSET", "WINDOW",
        "RETURNING", "OUTPUT", "OPTION", "FOR", "WHEN", "UNION", "INTERSECT", "EXCEPT", "MINUS",
    };

    /// <summary>What may follow CREATE, ALTER, DROP and TRUNCATE at the start of a statement.</summary>
    private static readonly HashSet<string> DdlObjects = new(StringComparer.Ordinal)
    {
        "TABLE", "VIEW", "INDEX", "UNIQUE", "PROCEDURE", "PROC", "FUNCTION", "TRIGGER", "PACKAGE", "TYPE", "SEQUENCE", "SYNONYM",
        "SCHEMA", "OR", "GLOBAL", "TEMPORARY", "TEMP", "UNLOGGED", "MATERIALIZED", "PUBLIC", "CLUSTERED", "NONCLUSTERED",
        "DATABASE", "USER", "ROLE", "EXTENSION", "SESSION", "SYSTEM",
    };

    private readonly TolerantSql _sql;
    private readonly List<Token> _t;
    private readonly int[] _depth;
    private readonly List<(int First, int End)> _statements = [];

    public ScopeReader(TolerantSql sql)
    {
        _sql = sql;
        _t = sql.Tokens;
        _depth = new int[_t.Count];
        FindStatements();
    }

    public DatabaseKind Dialect => _sql.Dialect;

    private bool IsMySql => Dialect == DatabaseKind.MySql;

    public IReadOnlyList<Token> Tokens => _t;

    /// <summary>Depth of the token inside its statement: unlike <see cref="Token.Depth"/>, a ';' always starts over.</summary>
    public int Depth(int token) => _depth[token];

    /// <summary>The statement where <paramref name="offset"/> is: its tokens, possibly none.</summary>
    public (int First, int End) StatementAt(int offset)
    {
        // The last statement that starts before the offset, unless a ';' closed it before.
        (int First, int End) found = (0, 0);
        var any = false;
        foreach (var statement in _statements)
        {
            if (_t[statement.First].Start >= offset)
            {
                if (!any)
                {
                    return (statement.First, statement.First);
                }

                break;
            }

            found = statement;
            any = true;
        }

        if (any && found.End < _t.Count && _t[found.End].Start < offset && IsTerminator(found.End))
        {
            return (found.End + 1, found.End + 1);
        }

        return found;
    }

    public bool IsWordAt(int token, int end, string upper) => token >= 0 && token < end && _t[token].IsWord(upper);

    /// <summary>The regions around token position <paramref name="at"/>, from the innermost to the whole statement.</summary>
    /// <param name="at">Index of the first token after the place looked at.</param>
    public List<Region> RegionsAround((int First, int End) statement, int at)
    {
        var open = new Stack<int>();
        for (var k = statement.First; k < at && k < statement.End; k++)
        {
            while (open.TryPeek(out var last) && _depth[k] <= _depth[last])
            {
                open.Pop();
            }

            if (_t[k].IsPunctuation('('))
            {
                open.Push(k);
            }
        }

        var regions = new List<Region>();
        foreach (var k in open)
        {
            var close = Close(k, statement.End);
            regions.Add(new Region(k + 1, close, _depth[k] + 1));
        }

        regions.Add(new Region(statement.First, statement.End, 0));
        return regions;
    }

    /// <summary>
    /// Index of the ')' that closes the '(' at <paramref name="open"/>, of the clause that ends it when it was left open, or
    /// <paramref name="end"/>.
    /// </summary>
    public int Close(int open, int end)
    {
        for (var k = open + 1; k < end; k++)
        {
            if (_depth[k] <= _depth[open])
            {
                return k;
            }
        }

        return end;
    }

    /// <summary>Index of the token after the (...) that starts at <paramref name="open"/>, at most <paramref name="end"/>.</summary>
    public int After(int open, int end)
    {
        var close = Close(open, end);
        return IsPunctuationAt(close, end, ')') ? close + 1 : close;
    }

    /// <summary>
    /// The verb the token is, or null. In MySQL, REPLACE counts as INSERT, INSERT() and REPLACE() are also functions, and the
    /// UPDATE of ON DUPLICATE KEY UPDATE (or FOR UPDATE, ON UPDATE) is not a verb.
    /// </summary>
    public string? VerbAt(int token)
    {
        var word = _t[token];
        if (word.Kind != TokenKind.Word)
        {
            return null;
        }

        if (!IsMySql)
        {
            return Verbs.Contains(word.Upper) ? word.Upper : null;
        }

        var before = token > 0 ? _t[token - 1] : default;
        return word.Upper switch
        {
            "SELECT" or "DELETE" => word.Upper,
            "UPDATE" when !before.IsWord("KEY") && !before.IsWord("FOR") && !before.IsWord("ON") => "UPDATE",
            "INSERT" or "REPLACE" when !IsPunctuationAt(token + 1, _t.Count, '(') && !before.IsWord("OR") => "INSERT",
            _ => null,
        };
    }

    /// <summary>MySQL: the UPDATE of ON DUPLICATE KEY UPDATE.</summary>
    public bool IsDuplicateKeyUpdate(int token) => IsMySql && token > 0 && _t[token].IsWord("UPDATE") && _t[token - 1].IsWord("KEY");

    /// <summary>MySQL: LOW_PRIORITY, IGNORE... between the verb and the table.</summary>
    public bool IsModifier(int token) =>
        IsMySql && _t[token].Kind == TokenKind.Word
        && _t[token].Upper is "LOW_PRIORITY" or "HIGH_PRIORITY" or "DELAYED" or "IGNORE" or "QUICK";

    /// <summary>True when the region is a query or a statement that has sources of its own.</summary>
    public bool IsQuery(Region region)
    {
        for (var k = region.First; k < region.End; k++)
        {
            if (_depth[k] == region.Depth && VerbAt(k) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The branch of the set operation (or the whole region) that holds <paramref name="at"/>.</summary>
    public Region Branch(Region region, int at)
    {
        var first = region.First;
        for (var k = region.First; k < region.End; k++)
        {
            if (_depth[k] == region.Depth && _t[k].Kind == TokenKind.Word && SetOperators.Contains(_t[k].Upper))
            {
                if (k >= at)
                {
                    return region with { First = first, End = k };
                }

                first = k + 1;
            }
        }

        return region with { First = first };
    }

    public IEnumerable<Region> Branches(Region region)
    {
        var first = region.First;
        while (true)
        {
            var branch = Branch(region with { First = first }, first);
            yield return branch;
            if (branch.End >= region.End)
            {
                yield break;
            }

            first = branch.End + 1;
        }
    }

    /// <summary>The CTEs a WITH at the start of the region declares.</summary>
    public List<ScopeCte> Ctes(Region region)
    {
        var ctes = new List<ScopeCte>();
        var k = region.First;

        // INSERT INTO t WITH ..., CREATE VIEW v AS WITH ...
        while (k < region.End && !(_depth[k] == region.Depth && _t[k].IsWord("WITH") && !IsPunctuationAt(k + 1, region.End, '(')))
        {
            if (_depth[k] == region.Depth && _t[k].IsWord("SELECT"))
            {
                return ctes;
            }

            k++;
        }

        k++;
        if (IsWordAt(k, region.End, "RECURSIVE"))
        {
            k++;
        }

        while (k < region.End && _t[k].IsIdentifier)
        {
            var name = _t[k];
            var nameToken = k;
            k++;
            IReadOnlyList<Token>? columns = null;
            if (IsPunctuationAt(k, region.End, '('))
            {
                columns = Names(k + 1, Close(k, region.End));
                k = After(k, region.End);
            }

            if (!IsWordAt(k, region.End, "AS"))
            {
                break;
            }

            k++;
            while (IsWordAt(k, region.End, "NOT") || IsWordAt(k, region.End, "MATERIALIZED"))
            {
                k++;
            }

            if (!IsPunctuationAt(k, region.End, '('))
            {
                break;
            }

            var end = Close(k, region.End);
            ctes.Add(new ScopeCte(Normalize(name), name.Value, nameToken, columns, k + 1, end));
            k = After(k, region.End);
            if (!IsPunctuationAt(k, region.End, ','))
            {
                break;
            }

            k++;
        }

        return ctes;
    }

    /// <summary>Every source of one branch, in the order written.</summary>
    public List<ScopeSource> Sources(Region branch)
    {
        var sources = new List<ScopeSource>();
        string? verb = null;
        var inFrom = false;
        for (var k = branch.First; k < branch.End; k++)
        {
            if (_depth[k] != branch.Depth)
            {
                continue;
            }

            var token = _t[k];
            if (token.IsPunctuation(',') && inFrom)
            {
                k = AddSource(sources, k + 1, branch) - 1;
                continue;
            }

            if (token.Kind != TokenKind.Word)
            {
                continue;
            }

            if (verb is null && VerbAt(k) is { } found)
            {
                verb = found;
                var next = k + 1;
                while (next < branch.End && IsModifier(next))
                {
                    next++;
                }

                // MySQL: DELETE a, b FROM ... names sources of its FROM, and UPDATE a, b SET ... has a list.
                if (verb == "UPDATE"
                    || (verb == "DELETE" && !IsMySql && !IsWordAt(next, branch.End, "FROM") && !IsWordAt(next, branch.End, "TOP")))
                {
                    inFrom = IsMySql;
                    k = AddSource(sources, SkipTop(next, branch.End), branch) - 1;
                }
                else if (verb == "INSERT" && !IsWordAt(next, branch.End, "INTO"))
                {
                    k = AddSource(sources, next, branch, isTarget: true) - 1; // T-SQL and MySQL: INTO is optional
                }

                continue;
            }

            switch (token.Upper)
            {
                case "FROM" when k == branch.First || !_t[k - 1].IsWord("DISTINCT"):
                case "JOIN" when !IsHintScope(k):
                case "APPLY":
                case "STRAIGHT_JOIN" when inFrom: // SELECT STRAIGHT_JOIN is an option
                    inFrom = true;
                    k = AddSource(sources, k + 1, branch) - 1;
                    break;
                case "USING" when verb == "MERGE" || (verb == "DELETE" && !IsPunctuationAt(k + 1, branch.End, '(')):
                    inFrom = verb == "DELETE";
                    if (IsMySql)
                    {
                        sources.Clear(); // DELETE FROM a, b USING ...: those were names of these
                    }

                    k = AddSource(sources, k + 1, branch) - 1;
                    break;
                case "INTO" when verb is "INSERT" or "MERGE":
                    k = AddSource(sources, k + 1, branch, isTarget: true) - 1;
                    break;
                case "PIVOT" or "UNPIVOT" when inFrom:
                    k = AddPivot(sources, k, branch) - 1;
                    break;
                default:
                    if (EndsFrom.Contains(token.Upper) && !IsHintScope(k) && !IsHintScope(k + 1))
                    {
                        inFrom = false;
                    }

                    break;
            }
        }

        return sources;
    }

    /// <summary>MySQL: the word after FOR in USE INDEX FOR JOIN (...), FOR ORDER BY (...), FOR GROUP BY (...).</summary>
    private bool IsHintScope(int k) =>
        IsMySql && k > 1 && k < _t.Count && _t[k - 1].IsWord("FOR") && (_t[k - 2].IsWord("INDEX") || _t[k - 2].IsWord("KEY"));

    private bool IsNotAlias(Token token) =>
        token.Kind == TokenKind.Word && (NotAlias.Contains(token.Upper) || (IsMySql && MySqlNotAlias.Contains(token.Upper)));

    public string Normalize(Token token) => ReferenceCollector.NormalizeIdentifier(token, Dialect);

    public bool IsPunctuationAt(int token, int end, char c) => token >= 0 && token < end && _t[token].IsPunctuation(c);

    /// <summary>The identifiers directly inside a list: (a, b).</summary>
    private List<Token> Names(int first, int end)
    {
        var names = new List<Token>();
        for (var k = first; k < end; k++)
        {
            if (_t[k].IsIdentifier && (k == first || _t[k - 1].IsPunctuation(',')))
            {
                names.Add(_t[k]);
            }
        }

        return names;
    }

    private int SkipTop(int k, int end)
    {
        if (!IsWordAt(k, end, "TOP"))
        {
            return k;
        }

        k++;
        k = IsPunctuationAt(k, end, '(') ? After(k, end) : k + 1;
        return IsWordAt(k, end, "PERCENT") ? k + 1 : k;
    }

    private int AddPivot(List<ScopeSource> sources, int k, Region branch)
    {
        var first = k++;
        while (k < branch.End && !_t[k].IsPunctuation('('))
        {
            k++;
        }

        k = k < branch.End ? After(k, branch.End) : k;
        var source = new ScopeSource { IsPivot = true, FirstToken = first, EndToken = k };
        sources.Add(source);
        return ReadAlias(source, k, branch.End);
    }

    /// <summary>Reads the source at <paramref name="k"/> and returns the token after it (after <paramref name="k"/> at least).</summary>
    private int AddSource(List<ScopeSource> sources, int k, Region branch, bool isTarget = false)
    {
        var end = branch.End;
        while (IsWordAt(k, end, "LATERAL") || (IsWordAt(k, end, "ONLY") && k + 1 < end && _t[k + 1].IsIdentifier))
        {
            k++;
        }

        if (k >= end)
        {
            return k;
        }

        if (_t[k].IsPunctuation('('))
        {
            var close = Close(k, end);
            var body = new Region(k + 1, close, branch.Depth + 1);
            var isQuery = body.First < body.End
                && (_t[body.First].IsWord("SELECT") || _t[body.First].IsWord("WITH") || _t[body.First].IsWord("VALUES")
                    || _t[body.First].IsPunctuation('('));
            if (!isQuery && body.First < body.End)
            {
                // (a JOIN b ON ...): its sources belong to this FROM.
                AddJoinGroup(sources, body);
                return After(k, end);
            }

            var derived = new ScopeSource { BodyFirst = body.First, BodyEnd = close, FirstToken = k, EndToken = After(k, end) };
            sources.Add(derived);
            return ReadAlias(derived, derived.EndToken, end);
        }

        if (!_t[k].IsIdentifier || (_t[k].IsWord("ROWS") && IsWordAt(k + 1, end, "FROM")) || IsNotAlias(_t[k]))
        {
            return k;
        }

        var first = k;
        var parts = new List<string> { Normalize(_t[k]) };
        k++;
        while (IsPunctuationAt(k, end, '.'))
        {
            k++;
            if (k < end && _t[k].IsIdentifier && !(_t[k].Start > _t[k - 1].End && NotAlias.Contains(_t[k].Upper)))
            {
                parts.Add(Normalize(_t[k]));
                k++;
            }
            else
            {
                parts.Add(""); // db..t, or a name still being typed
            }
        }

        var last = k - 1;
        var remote = parts.Count > 2;
        if (Dialect == DatabaseKind.Oracle && IsPunctuationAt(k, end, '@'))
        {
            remote = true;
            k++;
            while (k < end && (_t[k].IsIdentifier || _t[k].IsPunctuation('.')) && (k == last + 2 || _t[k].Start == _t[k - 1].End))
            {
                k++;
            }
        }

        var isFunction = false;
        if (IsPunctuationAt(k, end, '(') && !isTarget)
        {
            isFunction = true;
            k = After(k, end);
        }

        if (IsMySql && IsWordAt(k, end, "PARTITION") && IsPunctuationAt(k + 1, end, '('))
        {
            k = After(k + 1, end);
        }

        var source = new ScopeSource
        {
            Parts = parts,
            Written = _sql.Text[_t[first].Start.._t[last].End],
            Start = _t[first].Start,
            End = _t[last].End,
            FirstToken = first,
            EndToken = k,
            IsRemote = remote,
            IsFunction = isFunction,
            IsTarget = isTarget,
        };
        sources.Add(source);
        return isTarget && (IsMySql || IsPunctuationAt(k, end, '(')) ? k : ReadAlias(source, k, end);
    }

    private void AddJoinGroup(List<ScopeSource> sources, Region body)
    {
        var k = AddSource(sources, body.First, body);
        for (; k < body.End; k++)
        {
            if (_depth[k] == body.Depth && ((_t[k].IsWord("JOIN") && !IsHintScope(k)) || _t[k].IsWord("APPLY") || _t[k].IsWord("STRAIGHT_JOIN")
                || _t[k].IsPunctuation(',')))
            {
                k = AddSource(sources, k + 1, body) - 1;
            }
        }
    }

    private int ReadAlias(ScopeSource source, int k, int end)
    {
        if (IsWordAt(k, end, "AS"))
        {
            if (IsWordAt(k + 1, end, "OF"))
            {
                source.EndToken = k; // a flashback query: what follows is not a name
                return k;
            }

            k++;
        }

        if (k < end && _t[k].IsIdentifier && !IsNotAlias(_t[k]))
        {
            source.Alias = Normalize(_t[k]);
            source.WrittenAlias = _t[k].Value;
            k++;
            if (IsPunctuationAt(k, end, '('))
            {
                source.ColumnNames = Names(k + 1, Close(k, end));
                k = After(k, end);
            }
        }

        source.EndToken = k;
        return k;
    }

    private bool IsTerminator(int k) =>
        _t[k].Kind == TokenKind.Semicolon
        || (Dialect == DatabaseKind.SqlServer && StatementSplitter.IsGoLine(_sql.Text, _t, k))
        || (Dialect == DatabaseKind.Oracle && StatementSplitter.IsSlashLine(_sql.Text, _t, k));

    private void FindStatements()
    {
        var left = _sql.Problems.Where(problem => problem.Kind == SqlProblemKind.OpenParenthesis).Select(problem => problem.Start).ToHashSet();
        var open = new Stack<bool>(); // one per '(': true when it was never closed and holds no query
        var depth = 0;
        var first = 0;
        string? main = null;
        for (var k = 0; k < _t.Count; k++)
        {
            if (IsTerminator(k))
            {
                EndStatement(k);
                first = k + 1;
                main = null;
                depth = 0;
                open.Clear();
                continue;
            }

            var token = _t[k];
            if (token.IsPunctuation(')') && depth > 0)
            {
                depth--;
                open.Pop();
            }

            if (depth > 0 && token.Kind == TokenKind.Word)
            {
                if (VerbAt(k) is not null && open.Peek())
                {
                    open.Pop();
                    open.Push(false);
                }

                // SELECT upper( FROM t: the clause is not an argument, the ')' is missing.
                while (open.TryPeek(out var missing) && missing && token.Upper is "FROM" or "WHERE" or "GROUP" or "HAVING" or "UNION")
                {
                    open.Pop();
                    depth--;
                }
            }

            if (depth == 0 && token.Kind == TokenKind.Word)
            {
                if (k > first && StartsStatement(first, k, main))
                {
                    EndStatement(k);
                    first = k;
                    main = null;
                }

                var verb = VerbAt(k);
                if (verb is not null || token.Upper == "VALUES")
                {
                    main = verb is null ? "VALUES" : main is null or "INSERT" ? verb : main;
                }
            }

            _depth[k] = depth;
            if (token.IsPunctuation('('))
            {
                depth++;
                open.Push(left.Contains(token.Start));
            }
        }

        EndStatement(_t.Count);

        void EndStatement(int end)
        {
            if (end > first)
            {
                _statements.Add((first, end));
            }
        }
    }

    /// <summary>
    /// Whether the word at <paramref name="k"/> starts a statement although no ';' came before it: T-SQL does not need one, and
    /// neither does somebody who has not finished the statement above.
    /// </summary>
    private bool StartsStatement(int first, int k, string? main)
    {
        var word = _t[k].Upper;
        var previous = _t[k - 1];
        if (previous.IsPunctuation('.') || previous.IsPunctuation(',') || previous.IsPunctuation('=')
            || (k + 1 < _t.Count && (_t[k + 1].IsPunctuation('.') || _t[k + 1].IsPunctuation('='))))
        {
            return false;
        }

        var head = _t[first].Upper;
        var before = previous.Kind == TokenKind.Word ? previous.Upper : "";
        switch (word)
        {
            case "SELECT":
                return !SetOperators.Contains(before) && before is not ("ALL" or "DISTINCT" or "AS")
                    && (main is "SELECT" or "UPDATE" or "DELETE" or "MERGE" or "VALUES"
                        || head is not ("INSERT" or "REPLACE" or "WITH" or "CREATE" or "ALTER" or "EXPLAIN" or "DESCRIBE" or "DESC"));
            case "REPLACE" when !IsMySql || !IsWordAt(k + 1, _t.Count, "INTO"):
            case "UPDATE" when IsDuplicateKeyUpdate(k):
                return false;
            case "INSERT" or "UPDATE" or "DELETE" or "MERGE" or "REPLACE":
                return !(k + 1 < _t.Count && _t[k + 1].IsPunctuation('('))
                    && before is not ("THEN" or "FOR" or "ON" or "DO" or "OR" or "OF" or "AFTER" or "BEFORE" or "AS" or "LOCK")
                    && head is not ("GRANT" or "REVOKE" or "DENY")
                    && !(head is "WITH" or "EXPLAIN" or "DESCRIBE" or "DESC" && main is null);
            case "WITH":
                return k + 2 < _t.Count && _t[k + 1].IsIdentifier && !_t[k + 1].IsWord("ORDINALITY") && _t[k + 2].IsWord("AS")
                    && before is not "AS" && !(head == "INSERT" && main is "INSERT");
            case "CREATE" or "ALTER" or "DROP" or "TRUNCATE":
                return k + 1 < _t.Count && DdlObjects.Contains(_t[k + 1].Upper)
                    && head is not ("ALTER" or "GRANT" or "REVOKE" or "DENY" or "CREATE")
                    && !(IsMySql && before == "SHOW");
            case "DECLARE" or "EXEC" or "EXECUTE":
                return Dialect == DatabaseKind.SqlServer && head is not ("INSERT" or "GRANT" or "REVOKE" or "DENY" or "CREATE");
            default:
                return false;
        }
    }
}

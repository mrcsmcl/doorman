using Doorman.Core;

namespace Doorman.SqlAnalysis.Completion;

/// <summary>One question to <see cref="SqlCompletion"/>: finds out what may come at the cursor and collects it, best first.</summary>
internal sealed class CompletionRequest
{
    /// <summary>
    /// An alias is usually one letter, and Enter right after it must not write a keyword instead: where an alias may be typed,
    /// keywords are offered from this many letters on.
    /// </summary>
    private const int MinLettersWhereAliasFits = 2;

    /// <summary>After these an expression comes: columns, functions...</summary>
    private static readonly HashSet<string> BeforeExpression = new(StringComparer.Ordinal)
    {
        "SELECT", "DISTINCT", "ALL", "WHERE", "AND", "OR", "NOT", "ON", "HAVING", "BY", "WHEN", "THEN", "ELSE", "CASE", "IN", "LIKE",
        "ILIKE", "BETWEEN", "RETURNING", "LIMIT", "OFFSET", "RETURN", "IF", "WHILE", "ELSIF", "PRIOR", "ANY", "SOME", "ESCAPE",
        "OUTPUT", "TOP", "UNIQUE", "SET", "UNTIL", "PRINT", "FROM",
    };

    /// <summary>MySQL has more of them, and the options of SELECT.</summary>
    private static readonly HashSet<string> MySqlBeforeExpression = new(SqlVocabulary.MySqlSelectOptions, StringComparer.Ordinal)
    {
        "XOR", "DIV", "MOD", "REGEXP", "RLIKE", "BINARY", "INTERVAL",
    };

    /// <summary>Words that almost always come next, offered before the other keywords.</summary>
    private static readonly Dictionary<string, string[]> Followers = new(StringComparer.Ordinal)
    {
        ["GROUP"] = ["BY"],
        ["ORDER"] = ["BY"],
        ["PARTITION"] = ["BY"],
        ["CONNECT"] = ["BY"],
        ["INNER"] = ["JOIN"],
        ["OUTER"] = ["JOIN", "APPLY"],
        ["LEFT"] = ["JOIN", "OUTER"],
        ["RIGHT"] = ["JOIN", "OUTER"],
        ["FULL"] = ["JOIN", "OUTER"],
        ["CROSS"] = ["JOIN", "APPLY"],
        ["NATURAL"] = ["JOIN"],
        ["INSERT"] = ["INTO"],
        ["MERGE"] = ["INTO"],
        ["DELETE"] = ["FROM"],
        ["IS"] = ["NULL", "NOT"],
        ["NULLS"] = ["FIRST", "LAST"],
        ["UNION"] = ["ALL", "SELECT"],
        ["INTERSECT"] = ["SELECT"],
        ["EXCEPT"] = ["SELECT"],
        ["MINUS"] = ["SELECT"],
        ["CREATE"] = ["TABLE", "VIEW", "INDEX"],
        ["ALTER"] = ["TABLE", "VIEW", "INDEX"],
        ["DROP"] = ["TABLE", "VIEW", "INDEX"],
        ["TRUNCATE"] = ["TABLE"],
        ["PRIMARY"] = ["KEY"],
        ["FOREIGN"] = ["KEY"],
        ["DUPLICATE"] = ["KEY"],
    };

    private static readonly string[] StatementWords =
        ["SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "WITH", "CREATE", "ALTER", "DROP", "TRUNCATE", "EXEC", "CALL", "BEGIN", "DECLARE", "EXPLAIN", "GRANT", "REVOKE"];

    private static readonly string[] MySqlStatementWords =
        ["SELECT", "INSERT", "UPDATE", "DELETE", "REPLACE", "WITH", "CALL", "CREATE", "ALTER", "DROP", "TRUNCATE", "EXPLAIN", "GRANT", "REVOKE"];

    private static readonly string[] AfterSource =
        ["WHERE", "JOIN", "INNER", "LEFT", "ON", "ORDER", "GROUP", "RIGHT", "CROSS", "FULL", "UNION", "SET", "LIMIT"];

    private static readonly string[] AfterOperand =
        ["FROM", "AND", "OR", "AS", "IS", "IN", "LIKE", "BETWEEN", "NOT", "ORDER", "GROUP", "ASC", "DESC", "THEN", "ELSE", "END"];

    /// <summary>Built-in functions written without parentheses.</summary>
    private static readonly HashSet<string> WithoutParentheses = new(StringComparer.OrdinalIgnoreCase)
    {
        "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "LOCALTIMESTAMP", "CURRENT_USER", "CURRENT_SCHEMA",
    };

    private readonly TolerantSql _read;
    private readonly int _offset;
    private readonly SqlVocabulary _vocabulary;
    private readonly SqlCatalog _catalog;
    private readonly bool _automatic;
    private readonly ScopeReader _reader;
    private readonly List<Token> _t;
    private readonly ScopeColumns _columns;
    private readonly Collector _items;

    /// <summary>First token at or after the cursor, or the one being typed.</summary>
    private readonly int _at;
    private readonly bool _typing;
    private readonly bool _nothing;
    private readonly string _prefix = "";
    private readonly bool _quoted;
    private readonly int _start;
    private readonly int _end;
    private readonly bool _lower;
    private readonly (int First, int End) _statement;

    private List<Region> _regions = [];
    private List<ScopeCte> _ctes = [];

    public CompletionRequest(TolerantSql read, int offset, SqlVocabulary vocabulary, SqlCatalog catalog, bool automatic)
    {
        _read = read;
        _offset = offset;
        _vocabulary = vocabulary;
        _catalog = catalog;
        _automatic = automatic;
        _reader = new ScopeReader(read);
        _t = read.Tokens;
        _columns = new ScopeColumns(_reader, catalog, vocabulary);

        _at = _t.FindIndex(token => token.Start >= offset);
        _at = _at < 0 ? _t.Count : _at;
        _start = _end = offset;
        if (_at > 0 && _t[_at - 1] is var current && current.End >= offset)
        {
            // Numbers, parameters and variables: whatever comes next is not a name.
            _nothing = current.Kind is TokenKind.Number or TokenKind.Parameter
                || (current.Kind == TokenKind.Word && current.Value[0] is '@' or '#');
            if (current.IsIdentifier && !_nothing)
            {
                _quoted = current.Kind != TokenKind.Word;
                var closed = _quoted && current.End - current.Start > 1 && _read.Text[current.End - 1] == current.Value[^1];
                if (closed && offset == current.End && !IsOpen(current))
                {
                    _nothing = true; // [name]| is finished
                }
                else
                {
                    _at--;
                    _typing = true;
                    _start = current.Start;
                    _end = _read.Text.AsSpan(current.Start, current.End - current.Start).ContainsAny('\r', '\n') ? offset : current.End;
                    _prefix = _read.Text[(_quoted ? current.Start + 1 : current.Start)..offset];
                }
            }
        }

        _statement = _reader.StatementAt(_typing ? _start + 1 : offset);
        _statement.First = Math.Min(_statement.First, _at);
        _lower = IsLower();
        _items = new Collector(_prefix);
    }

    private int Previous => _at - 1;

    private bool IsMySql => _read.Dialect == DatabaseKind.MySql;

    public SqlCompletionResult Run()
    {
        if (_nothing || IsBind())
        {
            return SqlCompletionResult.None;
        }

        _regions = _reader.RegionsAround(_statement, _at);
        foreach (var region in _regions)
        {
            // Only the ones declared before the cursor: a CTE does not see the ones after it.
            _ctes.AddRange(_reader.Ctes(region).Where(cte => cte.NameToken < _at && !(IsInside(cte) && !IsRecursive(cte))));
        }

        _ctes = _ctes.OrderBy(cte => cte.NameToken).ToList();
        if (Previous >= _statement.First && _t[Previous].IsPunctuation('.'))
        {
            AddQualified();
        }
        else if (!AddByContext() && _automatic)
        {
            return SqlCompletionResult.None;
        }

        var items = _items.Take(SqlCompletion.MaxItems, out var truncated);
        return new SqlCompletionResult
        {
            Start = _start,
            End = _end,
            Items = items,
            IsIncomplete = truncated || _columns.Missing.Count > 0,
            Missing = _columns.Missing,
        };
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a quoted name the tokenizer had to close itself.</summary>
    private bool IsOpen(Token token) =>
        _read.Problems.Exists(problem => problem.Kind == SqlProblemKind.OpenIdentifier && problem.Start == token.Start);

    /// <summary>:name is a value to be asked for, not something of the database.</summary>
    private bool IsBind() => Previous >= 0 && _t[Previous].IsPunctuation(':') && _t[Previous].End == _start;

    private bool IsInside(ScopeCte cte) => _at >= cte.BodyFirst && _at <= cte.BodyEnd;

    private bool IsRecursive(ScopeCte cte)
    {
        // Oracle and SQL Server have no RECURSIVE word; PostgreSQL needs it.
        if (_read.Dialect is DatabaseKind.Oracle or DatabaseKind.SqlServer)
        {
            return true;
        }

        for (var k = _statement.First; k < cte.NameToken; k++)
        {
            if (_t[k].IsWord("RECURSIVE"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Keywords follow the way the user writes: the letters typed, or the first word of the statement.</summary>
    private bool IsLower()
    {
        foreach (var c in _prefix)
        {
            if (char.IsLetter(c))
            {
                return char.IsLower(c);
            }
        }

        return _statement.First < _t.Count && _statement.First < _at && _t[_statement.First] is { Kind: TokenKind.Word } first
            && first.Value.All(c => !char.IsLetter(c) || char.IsLower(c));
    }

    private bool WordAt(int k, string upper) => _reader.IsWordAt(k, _t.Count, upper) && k >= _statement.First;

    /// <summary>Token before <paramref name="k"/> at the same depth: a whole (...) is stepped over. -1 at the start of the region.</summary>
    private int Back(int k, Region region)
    {
        k--;
        while (k >= region.First && _reader.Depth(k) > region.Depth)
        {
            k--;
        }

        return k >= region.First ? k : -1;
    }

    // ---------------------------------------------------------------- qualifier.

    private void AddQualified()
    {
        var parts = new List<string>();
        var k = Previous;
        while (k > _statement.First && _t[k].IsPunctuation('.') && _t[k - 1].IsIdentifier)
        {
            parts.Insert(0, _reader.Normalize(_t[k - 1]));
            k -= 2;
        }

        if (parts.Count == 0 || (k >= _statement.First && _t[k].IsPunctuation('.')))
        {
            return; // db..name, 1.name
        }

        var first = k + 1;
        if (first > _statement.First && (_t[first - 1].IsPunctuation(':') || _t[first].Value.StartsWith('@')))
        {
            return;
        }

        if (parts.Count == 1 && NamePosition(first) is { } position)
        {
            if (position == Position.Relation)
            {
                AddRelations(parts[0], null);
                AddRoutines(parts[0], routine => routine.Kind == SqlRoutineKind.TableFunction);
            }
            else
            {
                AddRoutines(parts[0], CanCall(first - 1));
                AddMembers(parts[0]);
            }

            return;
        }

        if (parts.Count == 1)
        {
            foreach (var (sources, _) in Scopes())
            {
                if (sources.FirstOrDefault(source => Same(source.Qualifier, parts[0])) is { } source)
                {
                    AddColumns(source, null, 0);
                    return;
                }
            }

            if (TargetOfPseudoTable(parts[0]) is { } target)
            {
                AddColumns(target, null, 0);
                return;
            }

            if (_catalog.HasSchema(parts[0]))
            {
                AddRoutines(parts[0], routine => routine.Kind != SqlRoutineKind.TableFunction);
                AddRelations(parts[0], null);
                return;
            }

            AddMembers(parts[0]);
        }

        // The table was not read yet (SELECT CLIENTES.| before its FROM) or is written with its schema.
        if (parts.Count <= 2 && _catalog.Find(parts) is { } relation && _catalog.Follow(relation) is { } table
            && _columns.ShapeOf(table) is { } shape)
        {
            foreach (var column in shape.Columns)
            {
                AddColumn(new ScopeColumn(column.Name, _vocabulary.Write(column.Name), column.Type, column.IsKey), null, null, 0);
            }
        }
        else if (parts.Count == 2)
        {
            AddMembers(parts[1], parts[0]);
        }
    }

    /// <summary>
    /// inserted and deleted (T-SQL), excluded (PostgreSQL), the alias of the new row (MySQL: VALUES (...) AS name): the table
    /// being written.
    /// </summary>
    private ScopeSource? TargetOfPseudoTable(string name)
    {
        if (IsMySql)
        {
            return IsNewRow(name) ? InsertTarget() : null;
        }

        var fits = _read.Dialect == DatabaseKind.SqlServer
            ? Same(name, "inserted") || Same(name, "deleted")
            : _read.Dialect == DatabaseKind.PostgreSql && Same(name, "excluded");
        return fits ? _reader.Sources(_regions[^1]).FirstOrDefault() : null;
    }

    /// <summary>MySQL: the table of the INSERT the cursor is in.</summary>
    private ScopeSource? InsertTarget() => _reader.Sources(_regions[^1]).FirstOrDefault(source => source.IsTarget);

    /// <summary>MySQL: INSERT INTO t VALUES (...) AS name ON DUPLICATE KEY UPDATE; with (a, b) after it the columns have other names.</summary>
    private bool IsNewRow(string name)
    {
        for (var k = _statement.First + 1; k + 1 < _at; k++)
        {
            if (_t[k].IsWord("AS") && _reader.Depth(k) == 0 && _t[k + 1].IsIdentifier)
            {
                return Verb(_regions[^1]) == "INSERT" && Same(_reader.Normalize(_t[k + 1]), name) && !_reader.IsPunctuationAt(k + 2, _t.Count, '(');
            }
        }

        return false;
    }

    /// <summary>MySQL: the token comes after ON DUPLICATE KEY UPDATE.</summary>
    private bool IsAfterDuplicateKey(int token)
    {
        for (var k = token; k > _statement.First; k--)
        {
            if (_reader.IsDuplicateKeyUpdate(k))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>MySQL: the names between DELETE and FROM, up to the token at <paramref name="k"/>.</summary>
    private bool IsDeleteList(int k, Region region)
    {
        while (k > region.First && (_t[k].IsPunctuation(',') || _t[k].IsPunctuation('.') || _t[k].IsPunctuation('*') || _t[k].IsIdentifier)
            && !_t[k].IsWord("FROM") && _reader.VerbAt(k) is null)
        {
            k--;
        }

        return IsMySql && k >= region.First && _reader.VerbAt(k) == "DELETE";
    }

    /// <summary>MySQL calls a procedure with CALL and a function only inside an expression.</summary>
    private Func<SqlRoutine, bool> CanCall(int verb) =>
        IsMySql && WordAt(verb, "CALL") ? routine => routine.Kind == SqlRoutineKind.Procedure : _ => true;

    private enum Position
    {
        Relation,
        Routine,
    }

    /// <summary>What the name whose first token is <paramref name="first"/> must be, or null for an expression.</summary>
    private Position? NamePosition(int first)
    {
        var region = _regions[0];
        var previous = first - 1;
        if (previous < region.First)
        {
            // FROM (|: a parenthesized join.
            return IsSourceParenthesis(region) ? Position.Relation : null;
        }

        var token = _t[previous];
        if (token.IsPunctuation(','))
        {
            return IsInFrom(previous, region) || IsDeleteList(previous, region) ? Position.Relation : null;
        }

        if (_reader.IsModifier(previous))
        {
            var verb = previous;
            while (verb > region.First && _reader.IsModifier(verb))
            {
                verb--;
            }

            return _reader.VerbAt(verb) is "UPDATE" or "DELETE" ? Position.Relation : null;
        }

        if (token.Kind != TokenKind.Word)
        {
            return null;
        }

        var before = previous > region.First ? _t[previous - 1] : default;
        switch (token.Upper)
        {
            case "FROM" when !before.IsWord("DISTINCT") && !IsFunctionArgument(region):
            case "JOIN" or "APPLY" or "REFERENCES":
            case "STRAIGHT_JOIN" when Clause(previous - 1, region) is >= 0 and var clause && !_t[clause].IsWord("SELECT"):
            case "DESCRIBE" or "DESC" when IsMySql && previous == region.First:
            case "UPDATE" when !before.IsWord("FOR") && !before.IsWord("THEN") && !before.IsWord("DO") && !before.IsWord("ON")
                && !_reader.IsDuplicateKeyUpdate(previous):
            case "INTO" when Verb(region) is "INSERT" or "MERGE":
            case "USING" when Verb(region) is "MERGE" or "DELETE":
            case "TABLE" when !IsCreate(region) && !IsFunctionArgument(region):
            case "VIEW" when _t[region.First].Upper is "ALTER" or "DROP":
            case "TRUNCATE" when _read.Dialect is DatabaseKind.PostgreSql or DatabaseKind.MySql:
            case "ONLY" when before.IsWord("FROM") || before.IsWord("UPDATE") || before.IsWord("JOIN"):
            case "ON" when _t[region.First].Upper is "GRANT" or "REVOKE" or "CREATE" && !HasQueryVerb(region):
                return Position.Relation;
            case "DELETE" when _read.Dialect != DatabaseKind.PostgreSql && previous == region.First:
                return Position.Relation;
            case "EXEC" or "EXECUTE" or "CALL":
                return Position.Routine;
            case "PROCEDURE" or "PROC" or "FUNCTION" or "PACKAGE" or "BODY" when _t[region.First].Upper is "ALTER" or "DROP":
                return Position.Routine;
            default:
                return null;
        }
    }

    private bool HasQueryVerb(Region region)
    {
        for (var k = region.First; k < _at; k++)
        {
            if (_reader.Depth(k) == region.Depth && _t[k].Kind == TokenKind.Word && _t[k].Upper is "SELECT" or "MERGE")
            {
                return true;
            }
        }

        return false;
    }

    private bool IsCreate(Region region) => region.First < _t.Count && _t[region.First].IsWord("CREATE");

    /// <summary>EXTRACT(YEAR FROM |), TRIM(BOTH ' ' FROM |): inside parentheses that hold no query.</summary>
    private bool IsFunctionArgument(Region region) => region.Depth > 0 && !_reader.IsQuery(region);

    private bool IsSourceParenthesis(Region region)
    {
        var open = region.First - 1;
        if (region.Depth == 0 || open <= _statement.First || _regions.Count < 2)
        {
            return false;
        }

        var before = _t[open - 1];
        return before.IsWord("FROM") || before.IsWord("JOIN") || (before.IsPunctuation(',') && IsInFrom(open - 1, _regions[1]));
    }

    /// <summary>The verb of the branch, as far as the cursor.</summary>
    private string? Verb(Region region)
    {
        string? verb = null;
        for (var k = _reader.Branch(region, _at).First; k < _at; k++)
        {
            if (_reader.Depth(k) == region.Depth && _reader.VerbAt(k) is { } found)
            {
                if (found == "SELECT")
                {
                    return "SELECT";
                }

                verb ??= found;
            }
        }

        return verb;
    }

    /// <summary>The word that governs <paramref name="from"/>: the nearest clause before it at the same depth.</summary>
    private int Clause(int from, Region region)
    {
        for (var k = from; k >= region.First; k--)
        {
            if (_reader.Depth(k) == region.Depth && _t[k].Kind == TokenKind.Word
                && _t[k].Upper is "SELECT" or "FROM" or "WHERE" or "ON" or "SET" or "HAVING" or "BY" or "VALUES" or "INTO" or "UPDATE"
                    or "USING" or "RETURNING" or "OUTPUT" or "LIMIT" or "JOIN" or "APPLY" or "EXEC" or "EXECUTE" or "CALL" or "DECLARE"
                    or "TABLE" or "WITH" or "GRANT" or "REVOKE" or "CREATE" or "ALTER" or "WHEN" or "CONNECT" or "START"
                && !(IsMySql && _t[k].IsWord("VALUES") && IsAfterDuplicateKey(k))) // there it is the function VALUES(column)
            {
                return k;
            }
        }

        return -1;
    }

    private bool IsInFrom(int comma, Region region)
    {
        var clause = Clause(comma, region);
        if (clause >= 0 && _t[clause].IsWord("ON"))
        {
            // FROM a JOIN b ON (...), |
            return (Verb(region) == "SELECT" || (IsMySql && Verb(region) is "UPDATE" or "DELETE")) && !IsCreate(region);
        }

        if (IsMySql && clause >= 0 && _t[clause].IsWord("UPDATE"))
        {
            return !_reader.IsDuplicateKeyUpdate(clause); // UPDATE a, | SET ...
        }

        return clause >= 0 && _t[clause].Upper is "FROM" or "JOIN" or "APPLY" or "USING" && !IsFunctionArgument(region)
            && !(_t[clause].IsWord("FROM") && clause > region.First && _t[clause - 1].IsWord("DISTINCT"));
    }

    // ---------------------------------------------------------------- unqualified

    /// <returns>True when a name must come here: what an automatic question may answer.</returns>
    private bool AddByContext()
    {
        var region = _regions[0];
        if (NamePosition(_at) is { } position)
        {
            if (position == Position.Routine)
            {
                AddRoutines(null, CanCall(Previous));
                AddSchemas();
                return true;
            }

            var isDelete = IsDeleteList(Previous, region);
            if (isDelete)
            {
                AddDeletable(region);
            }

            AddCtes();
            AddRelations(null, Referenced());
            AddRoutines(null, routine => routine.Kind == SqlRoutineKind.TableFunction);
            AddSchemas();
            if (_t[Previous].Kind == TokenKind.Word)
            {
                AddKeywords(isDelete || _t[Previous].Upper == "DELETE" ? ["FROM"] : ["SELECT", "LATERAL", "ONLY", "TABLE"], onlyThese: true);
            }

            return true;
        }

        var previous = Previous >= region.First ? Previous : -1;
        if (previous < 0)
        {
            return AddAtStart(region);
        }

        var token = _t[previous];
        if (token.IsWord("AS"))
        {
            AddAfterAs(region);
            return false;
        }

        if (IsMySql && AddMySql(region, previous))
        {
            return true;
        }

        if (token.IsWord("ON") && IsJoinCondition(previous, region))
        {
            AddJoinConditions(region, previous);
            AddExpression(region, 1);
            return true;
        }

        if (token.IsWord("SET") || token.IsPunctuation(','))
        {
            var clause = Clause(previous, region);
            if (clause >= 0 && _t[clause].IsWord("SET") && IsUpdate(region, clause) is { } target)
            {
                AddColumns(target, null, 0);
                return true;
            }
        }

        if (IsOperand(previous, region))
        {
            return AddAfterOperand(region, previous);
        }

        if (token.Kind == TokenKind.Word && Followers.TryGetValue(token.Upper, out var followers))
        {
            AddKeywords(followers, onlyThese: false);
            return false;
        }

        if (token.Kind == TokenKind.Word && !IsBeforeExpression(token.Upper))
        {
            AddKeywords([], onlyThese: false);
            return false;
        }

        AddExpression(region, 0);
        return token.Kind == TokenKind.Word && token.Upper is "WHERE" or "AND" or "OR" or "HAVING" or "BY" or "SET";
    }

    private bool IsBeforeExpression(string upper) =>
        BeforeExpression.Contains(upper) || (IsMySql && MySqlBeforeExpression.Contains(upper));

    /// <summary>
    /// The places only MySQL has: INSERT INTO t SET |, ON DUPLICATE KEY UPDATE | and the SET of an UPDATE of several tables.
    /// False when it is none of them.
    /// </summary>
    private bool AddMySql(Region region, int previous)
    {
        var token = _t[previous];
        if (token.IsWord("KEY") && WordAt(previous - 1, "DUPLICATE"))
        {
            AddKeywords(["UPDATE"], onlyThese: true);
            return true;
        }

        if (token.IsWord("ON") && _t[region.First].IsWord("INSERT") && !IsJoinCondition(previous, region))
        {
            AddKeywords(["DUPLICATE"], onlyThese: true);
            return true;
        }

        var clause = token.IsPunctuation(',') ? Clause(previous, region)
            : token.IsWord("SET") || _reader.IsDuplicateKeyUpdate(previous) ? previous
            : -1;
        if (clause < 0 || !(_t[clause].IsWord("SET") || _reader.IsDuplicateKeyUpdate(clause)))
        {
            return false;
        }

        if (_reader.IsDuplicateKeyUpdate(clause) || Verb(region) == "INSERT")
        {
            if (InsertTarget() is { } target)
            {
                AddColumns(target, null, 0);
            }

            return true;
        }

        var sources = SourcesAt(region);
        if (Verb(region) != "UPDATE" || sources.Count < 2)
        {
            return false;
        }

        foreach (var source in sources)
        {
            AddColumns(source, source.WrittenQualifier, 0);
        }

        return true;
    }

    /// <summary>MySQL: DELETE | FROM clientes c JOIN ...: the tables of the FROM, by the names they have there.</summary>
    private void AddDeletable(Region region)
    {
        foreach (var source in SourcesAt(region).Where(source => source.WrittenQualifier is not null && !source.IsDerived))
        {
            _items.Add(
                Unquote(source.WrittenQualifier!), source.WrittenQualifier!, SqlSuggestionKind.Alias, source.Alias is null ? null : source.Written, 0);
        }
    }

    /// <summary>The first word of a statement or of a (...).</summary>
    private bool AddAtStart(Region region)
    {
        if (region.Depth == 0)
        {
            AddSnippets();
            AddKeywords(IsMySql ? MySqlStatementWords : StatementWords, onlyThese: false);
            return false;
        }

        var open = region.First - 1;
        var outer = _regions[1];
        var before = open > _statement.First ? _t[open - 1] : default;
        if (IsInsertColumns(open, outer) is { } target)
        {
            AddColumns(target, null, 0);
            return true;
        }

        if (before.IsWord("AS") || IsSourceParenthesis(region))
        {
            AddKeywords(["SELECT", "WITH", "VALUES"], onlyThese: true);
            return false;
        }

        if (before.IsWord("USING") && Verb(outer) == "SELECT")
        {
            foreach (var source in SourcesAt(outer))
            {
                AddColumns(source, null, 0);
            }

            return true;
        }

        if (IsCreate(_regions[^1]) && !_regions.Exists(_reader.IsQuery))
        {
            AddKeywords([], onlyThese: false);
            return false;
        }

        AddExpression(region, 0);
        AddKeywords(["SELECT"], onlyThese: true);
        return false;
    }

    private void AddAfterAs(Region region)
    {
        // CAST(x AS |) is a type; CREATE VIEW v AS | is a query; anywhere else a new name is being typed.
        if (IsFunctionArgument(region))
        {
            AddKeywords([], onlyThese: false);
        }
        else if (IsCreate(region) && !HasQueryVerb(region))
        {
            AddKeywords(["SELECT", "WITH", "BEGIN"], onlyThese: true);
        }
    }

    /// <summary>The table of INSERT INTO t (|.</summary>
    private ScopeSource? IsInsertColumns(int open, Region outer)
    {
        if (Verb(outer) is not ("INSERT" or "MERGE"))
        {
            return null;
        }

        var sources = _reader.Sources(_reader.Branch(outer, open));
        return sources.FirstOrDefault(source => source.IsTarget && source.EndToken == open)
            ?? (open > 0 && _t[open - 1].IsWord("INSERT") ? sources.FirstOrDefault(source => source.IsTarget) : null);
    }

    /// <summary>The table whose columns come after the SET at <paramref name="set"/>; null when it is not the SET of an UPDATE.</summary>
    private ScopeSource? IsUpdate(Region region, int set)
    {
        var sources = SourcesAt(region);
        for (var k = set - 1; k >= region.First; k--)
        {
            if (_reader.Depth(k) == region.Depth && _t[k].IsWord("UPDATE"))
            {
                var target = sources.FirstOrDefault(source => source.FirstToken > k) is { } after && after.FirstToken < set
                    ? after
                    : sources.FirstOrDefault(source => source.IsTarget);
                return target is null ? null : Resolve(target, sources);
            }
        }

        return null;
    }

    /// <summary>T-SQL writes UPDATE c ... FROM CLIENTES c: the table is the one with that alias.</summary>
    private static ScopeSource Resolve(ScopeSource source, List<ScopeSource> sources) =>
        source is { Alias: null, Parts.Count: 1 }
        && sources.FirstOrDefault(other => other != source && Same(other.Alias, source.Parts[0])) is { } named
            ? named
            : source;

    private bool IsJoinCondition(int on, Region region)
    {
        for (var k = Back(on, region); k >= 0; k = Back(k, region))
        {
            if (_t[k].Kind != TokenKind.Word)
            {
                continue;
            }

            if (_t[k].Upper is "JOIN" or "USING" or "STRAIGHT_JOIN")
            {
                return true;
            }

            if (_t[k].Upper is "ON" or "FROM" or "WHERE" or "SELECT" or "CREATE" or "GRANT" or "REVOKE")
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>True when the token ends a value or a name, so an operator, a keyword or an alias comes next.</summary>
    private bool IsOperand(int k, Region region)
    {
        var token = _t[k];
        switch (token.Kind)
        {
            case TokenKind.Text or TokenKind.Number or TokenKind.Parameter or TokenKind.QuotedIdentifier or TokenKind.BracketIdentifier:
                return true;
            case TokenKind.Punctuation when token.IsPunctuation(')'):
                return true;
            case TokenKind.Punctuation when token.IsPunctuation('*'):
                return k == region.First || _t[k - 1].IsPunctuation(',') || _t[k - 1].IsPunctuation('.')
                    || (_t[k - 1].Kind == TokenKind.Word && IsBeforeExpression(_t[k - 1].Upper));
            case TokenKind.Word:
                return (k > region.First && _t[k - 1].IsPunctuation('.'))
                    || (!IsBeforeExpression(token.Upper) && !Followers.ContainsKey(token.Upper) && !_vocabulary.IsReserved(token.Value))
                    || token.Upper is "END" or "NULL";
            default:
                return false;
        }
    }

    private bool AddAfterOperand(Region region, int previous)
    {
        var clause = Clause(previous, region);
        var word = clause < 0 ? "" : _reader.IsDuplicateKeyUpdate(clause) ? "SET" : _t[clause].Upper;
        var inFrom = word is "FROM" or "JOIN" or "APPLY" or "USING" or "UPDATE" or "INTO";
        var aliasFits = inFrom || (word == "SELECT" && !_t[previous].IsPunctuation('*'));
        if (_quoted || (aliasFits && _typing && _prefix.Length < MinLettersWhereAliasFits))
        {
            return false;
        }

        AddKeywords(inFrom ? AfterSource : AfterOperand, onlyThese: false);
        return false;
    }

    private void AddExpression(Region region, int rank)
    {
        var inner = true;
        var seesTarget = Verb(_regions[^1]) == "MERGE" || (IsMySql && IsAfterDuplicateKey(Previous));
        foreach (var (sources, _) in Scopes())
        {
            var visible = sources.Where(source => !source.IsTarget || sources.Count == 1 || seesTarget).ToList();
            visible.RemoveAll(source => Resolve(source, visible) != source);
            foreach (var source in visible)
            {
                AddColumns(source, inner && visible.Count == 1 ? null : source.WrittenQualifier, inner ? rank : rank + 1);
            }

            if (visible.Count > 1 || !inner)
            {
                foreach (var source in visible.Where(source => source.WrittenQualifier is not null))
                {
                    _items.Add(Unquote(source.WrittenQualifier!), source.WrittenQualifier!, SqlSuggestionKind.Alias, source.Alias is null ? null : source.Written, rank + 1);
                }
            }

            inner = false;
        }

        if (!_quoted)
        {
            AddFunctions(rank + 2);
        }

        AddRoutines(null, routine => routine.Kind is SqlRoutineKind.Function or SqlRoutineKind.Package, rank + 3);
        AddSchemas(rank + 4);
        AddKeywords(["CASE", "NOT", "EXISTS", "NULL", "DISTINCT", "SELECT"], onlyThese: false, rank + 3);
    }

    private string Unquote(string written) =>
        written.Length > 1 && _vocabulary.IsNameQuote(written[0]) ? written[1..^1] : written;

    // ---------------------------------------------------------------- scopes

    /// <summary>
    /// The sources seen from the cursor, one list per query, from the innermost out. A query of the FROM clause or of a CTE does
    /// not see the query around it, unless it is LATERAL (or APPLY).
    /// </summary>
    private IEnumerable<(List<ScopeSource> Sources, Region Region)> Scopes()
    {
        var hidden = false;
        for (var i = 0; i < _regions.Count; i++)
        {
            var region = _regions[i];
            if (_reader.IsQuery(region))
            {
                if (!hidden)
                {
                    yield return (SourcesAt(region), region);
                }

                hidden = false;
            }

            if (i + 1 < _regions.Count && (_reader.IsQuery(region) || i == 0))
            {
                var open = region.First - 1;
                var before = open > _statement.First ? _t[open - 1] : default;
                hidden |= before.IsWord("FROM") || before.IsWord("JOIN") || before.IsWord("AS") || before.IsWord("MATERIALIZED")
                    || before.IsWord("USING") || (before.IsPunctuation(',') && IsInFrom(open - 1, _regions[i + 1]));
            }
        }
    }

    private List<ScopeSource> SourcesAt(Region region)
    {
        var sources = _reader.Sources(_reader.Branch(region, _at));

        // What is being typed right now is not a source yet.
        if (_typing)
        {
            sources.RemoveAll(source => source.Parts.Count > 0 && source.FirstToken <= _at && _start < source.End && _start >= source.Start);
        }

        return sources;
    }

    // ---------------------------------------------------------------- foreign keys

    /// <summary>Tables the ones already read point at: the likely next JOIN.</summary>
    private HashSet<(string, string)>? Referenced()
    {
        if (Previous < 0 || !(_t[Previous].IsWord("JOIN") || _t[Previous].IsWord("STRAIGHT_JOIN")))
        {
            return null;
        }

        var referenced = new HashSet<(string, string)>();
        foreach (var source in SourcesAt(_regions[0]))
        {
            if (_columns.RelationOf(source, _ctes)?.Shape is { } shape)
            {
                referenced.UnionWith(shape.ForeignKeys.Select(key => (key.ReferencedSchema, key.ReferencedTable)));
            }
        }

        return referenced;
    }

    private void AddJoinConditions(Region region, int on)
    {
        var sources = SourcesAt(region).Where(source => source.FirstToken < on && source.WrittenQualifier is not null).ToList();
        if (sources.Count < 2)
        {
            return;
        }

        var joined = sources[^1];
        var joinedTable = _columns.RelationOf(joined, _ctes);
        if (joinedTable is null)
        {
            return;
        }

        var joinedShape = _columns.ShapeOf(joinedTable);
        for (var i = sources.Count - 2; i >= 0; i--)
        {
            var other = sources[i];
            if (_columns.RelationOf(other, _ctes) is not { } otherTable)
            {
                continue;
            }

            var otherShape = _columns.ShapeOf(otherTable);
            AddKeys(joined, joinedShape, other, otherTable);
            AddKeys(other, otherShape, joined, joinedTable); // a table joined to itself gets both directions
        }

        void AddKeys(ScopeSource from, SqlTableShape? shape, ScopeSource to, SqlRelation table)
        {
            foreach (var key in shape?.ForeignKeys ?? [])
            {
                if (key.Columns.Count == 0 || key.Columns.Count != key.ReferencedColumns.Count
                    || !Same(key.ReferencedTable, table.Name) || !Same(key.ReferencedSchema, table.Schema))
                {
                    continue;
                }

                var condition = string.Join(
                    _lower ? " and " : " AND ",
                    key.Columns.Zip(
                        key.ReferencedColumns,
                        (a, b) => $"{from.WrittenQualifier}.{_vocabulary.Write(a)} = {to.WrittenQualifier}.{_vocabulary.Write(b)}"));
                _items.Add(condition, condition, SqlSuggestionKind.Join, null, 0);
            }
        }
    }

    // ---------------------------------------------------------------- items

    private string Name(string name) => _vocabulary.Write(name, _quoted);

    private void AddColumns(ScopeSource source, string? qualifier, int rank)
    {
        if (_columns.Of(source, _ctes) is not { } columns)
        {
            return;
        }

        foreach (var column in columns)
        {
            AddColumn(column, qualifier, source.Qualifier, rank);
        }
    }

    private void AddColumn(ScopeColumn column, string? qualifier, string? table, int rank)
    {
        // Inside a quote only the name itself can be written.
        var insert = _quoted ? _vocabulary.Write(column.Name, true) : qualifier is null ? column.Insert : $"{qualifier}.{column.Insert}";
        var detail = qualifier is null || table is null ? column.Type : column.Type is null ? table : $"{table} · {column.Type}";
        _items.Add(column.Name, insert, column.IsKey ? SqlSuggestionKind.KeyColumn : SqlSuggestionKind.Column, detail, rank);
    }

    private void AddCtes()
    {
        foreach (var cte in _ctes)
        {
            _items.Add(cte.Name, cte.Written, SqlSuggestionKind.Cte, null, 0);
        }
    }

    /// <param name="schema">Only this schema, and the name alone is written; null: every schema, qualified when it must be.</param>
    /// <param name="first">Relations to put first.</param>
    private void AddRelations(string? schema, HashSet<(string, string)>? first)
    {
        foreach (var relation in _catalog.Relations)
        {
            if (schema is not null && !Same(relation.Schema, schema))
            {
                continue;
            }

            if (!_items.Accepts(relation.Name))
            {
                continue;
            }

            var kind = relation.Kind switch
            {
                SqlRelationKind.View => SqlSuggestionKind.View,
                SqlRelationKind.Synonym => SqlSuggestionKind.Synonym,
                _ => SqlSuggestionKind.Table,
            };
            var bare = schema is not null || (_catalog.IsInPath(relation.Schema) && _catalog.Find([relation.Name]) == relation);
            var rank = first is not null && first.Contains((relation.Schema, relation.Name)) ? 0 : bare ? 1 : 2;
            _items.Add(
                relation.Name,
                bare ? Name(relation.Name) : $"{Name(relation.Schema)}.{Name(relation.Name)}",
                kind,
                schema is null ? relation.Schema : null,
                rank);
        }
    }

    private void AddRoutines(string? schema, Func<SqlRoutine, bool> fits, int rank = 1)
    {
        foreach (var routine in _catalog.Routines)
        {
            if (routine.Package is not null || (schema is not null && !Same(routine.Schema, schema))
                || !_items.Accepts(routine.Name) || !fits(routine))
            {
                continue;
            }

            // A T-SQL scalar function is always called with its schema.
            var bare = schema is not null
                || (_catalog.IsInPath(routine.Schema)
                    && !(_read.Dialect == DatabaseKind.SqlServer && routine.Kind == SqlRoutineKind.Function));
            _items.Add(
                routine.Name,
                bare ? Name(routine.Name) : $"{Name(routine.Schema)}.{Name(routine.Name)}",
                routine.Kind switch
                {
                    SqlRoutineKind.Procedure => SqlSuggestionKind.Procedure,
                    SqlRoutineKind.Package => SqlSuggestionKind.Package,
                    _ => SqlSuggestionKind.Function,
                },
                schema is null ? routine.Schema : null,
                bare ? rank : rank + 1);
        }
    }

    private void AddMembers(string package, string? schema = null)
    {
        foreach (var routine in _catalog.Routines)
        {
            if (routine.Package is not null && Same(routine.Package, package) && (schema is null ? _catalog.IsInPath(routine.Schema) : Same(routine.Schema, schema)))
            {
                _items.Add(
                    routine.Name,
                    Name(routine.Name),
                    routine.Kind == SqlRoutineKind.Procedure ? SqlSuggestionKind.Procedure : SqlSuggestionKind.Function,
                    null,
                    0);
            }
        }
    }

    private void AddSchemas(int rank = 3)
    {
        foreach (var schema in _catalog.Schemas)
        {
            _items.Add(schema, Name(schema), SqlSuggestionKind.Schema, null, rank);
        }
    }

    private void AddFunctions(int rank)
    {
        var called = _at + (_typing ? 1 : 0) < _t.Count && _t[_at + (_typing ? 1 : 0)].IsPunctuation('(');
        foreach (var function in _vocabulary.Functions)
        {
            var name = Cased(function);
            var bare = called || WithoutParentheses.Contains(function);
            _items.Add(name, bare ? name : name + "($0)", SqlSuggestionKind.Function, null, rank, !bare);
        }
    }

    private void AddKeywords(IReadOnlyList<string> first, bool onlyThese, int rank = 2)
    {
        if (_quoted)
        {
            return;
        }

        foreach (var word in first)
        {
            if (_vocabulary.Keywords.Contains(word, StringComparer.OrdinalIgnoreCase))
            {
                _items.Add(Cased(word), Cased(word), SqlSuggestionKind.Keyword, null, rank);
            }
        }

        if (!onlyThese)
        {
            foreach (var word in _vocabulary.Keywords.Where(word => !first.Contains(word)))
            {
                _items.Add(Cased(word), Cased(word), SqlSuggestionKind.Keyword, null, rank + 4);
            }
        }
    }

    private void AddSnippets()
    {
        if (_quoted)
        {
            return;
        }

        // The table first, then the columns: with the table known, its columns are suggested. The UPDATE brings its WHERE.
        var rows = IsMySql ? "\n" + Cased("LIMIT") + " ${3:100}$0" : "$0";
        _items.Add("sel", Cased("SELECT") + " ${2:*}\n" + Cased("FROM") + " $1" + rows, SqlSuggestionKind.Snippet, "SELECT", 0, true);
        _items.Add(
            "upd", Cased("UPDATE") + " $1\n" + Cased("SET") + " $2\n" + Cased("WHERE") + " $0", SqlSuggestionKind.Snippet, "UPDATE", 0, true);
    }

    private string Cased(string word) => _lower ? word.ToLowerInvariant() : word.ToUpperInvariant();

    /// <summary>Keeps what fits the typed letters, in order: how well it fits, then how likely it is here, then as added.</summary>
    private sealed class Collector(string prefix)
    {
        /// <summary>What is kept per level: enough to fill an answer with the best ones.</summary>
        private const int MaxPerLevel = 400;

        private readonly SortedDictionary<int, List<SqlSuggestion>> _levels = [];
        private readonly HashSet<(string, SqlSuggestionKind)> _seen = [];
        private bool _dropped;

        public bool Accepts(string label) => Fit(label) >= 0;

        public void Add(string label, string insert, SqlSuggestionKind kind, string? detail, int rank, bool isSnippet = false)
        {
            var fit = Fit(label);
            if (fit < 0)
            {
                return;
            }

            var level = (fit * 16) + rank;
            if (!_levels.TryGetValue(level, out var items))
            {
                items = [];
                _levels[level] = items;
            }

            if (items.Count >= MaxPerLevel)
            {
                _dropped = true;
            }
            else if (_seen.Add((insert, kind == SqlSuggestionKind.KeyColumn ? SqlSuggestionKind.Column : kind)))
            {
                items.Add(new SqlSuggestion(label, insert, kind, detail, isSnippet));
            }
        }

        public IReadOnlyList<SqlSuggestion> Take(int limit, out bool truncated)
        {
            var all = _levels.Values.SelectMany(items => items).DistinctBy(item => (item.Insert.ToUpperInvariant(), item.IsSnippet ? 1 : 0)).ToList();
            truncated = _dropped || all.Count > limit;
            return all.Count > limit ? all.GetRange(0, limit) : all;
        }

        /// <summary>0: starts with what was typed. 1: one of its words does (CLIENTE_ID, ClienteId). -1: does not fit.</summary>
        private int Fit(string label)
        {
            if (prefix.Length == 0 || label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            for (var i = label.IndexOf(prefix, 1, StringComparison.OrdinalIgnoreCase); i > 0; i = label.IndexOf(prefix, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                if (!char.IsLetterOrDigit(label[i - 1]) || (char.IsUpper(label[i]) && char.IsLower(label[i - 1])))
                {
                    return 1;
                }
            }

            return -1;
        }
    }
}

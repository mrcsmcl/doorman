using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// MySQL and MariaDB classification of one statement. Everything that names a table must be read by
/// <see cref="MySqlTableReader"/>; what is not understood is refused. Rules that MySQL adds:
/// <list type="bullet">
/// <item>A call that is not a known built-in (<see cref="MySqlFunctions"/>) is code: a SELECT with one becomes
/// <see cref="StatementKind.Execute"/>, a write also needs the ProceduralCode permission.</item>
/// <item>REPLACE deletes the rows it replaces (Insert + Delete); ON DUPLICATE KEY UPDATE also needs Update.</item>
/// <item>UPDATE and DELETE list every table of their joins, the written ones first.</item>
/// <item>FOR UPDATE, FOR SHARE, LOCK IN SHARE MODE, GET_LOCK... and LOCK TABLES (also refused) are locks.</item>
/// <item>SELECT ... INTO, LOAD, HANDLER, SET, DO, PREPARE, DELIMITER and anything not recognized are refused, and so are
/// routines with a BEGIN ... END body, which need a delimiter.</item>
/// </list>
/// </summary>
internal sealed class MySqlClassifier
{
    /// <summary>Reserved words, which cannot name a function unless quoted, that are syntax before a '('.</summary>
    private static readonly HashSet<string> SyntaxBeforeParen = new(StringComparer.Ordinal)
    {
        "ALL", "AND", "AS", "BETWEEN", "BY", "CASE", "DISTINCT", "DISTINCTROW", "DIV", "ELSE", "EXISTS", "FROM", "HAVING",
        "IN", "INDEX", "INTO", "JOIN", "KEY", "LIKE", "NOT", "ON", "OR", "PARTITION", "REGEXP", "RLIKE", "SELECT", "SET",
        "STRAIGHT_JOIN", "THEN", "UNION", "USING", "WHEN", "WHERE", "WITH", "XOR",
    };

    /// <summary>Functions whose arguments can have a FROM: EXTRACT(YEAR FROM d), TRIM('x' FROM s), SUBSTRING(s FROM 2).</summary>
    private static readonly HashSet<string> FromArguments = new(StringComparer.Ordinal)
    {
        "EXTRACT", "TRIM", "SUBSTRING", "SUBSTR", "MID",
    };

    private static readonly HashSet<string> SelectModifiers = new(StringComparer.Ordinal)
    {
        "ALL", "DISTINCT", "DISTINCTROW", "HIGH_PRIORITY", "STRAIGHT_JOIN", "SQL_SMALL_RESULT", "SQL_BIG_RESULT",
        "SQL_BUFFER_RESULT", "SQL_NO_CACHE", "SQL_CACHE", "SQL_CALC_FOUND_ROWS",
    };

    private static readonly HashSet<string> DdlObjects = new(StringComparer.Ordinal)
    {
        "TABLE", "VIEW", "INDEX", "TRIGGER", "PROCEDURE", "FUNCTION", "EVENT", "DATABASE", "SCHEMA", "USER", "ROLE", "SERVER",
        "TABLESPACE", "SEQUENCE",
    };

    private static readonly HashSet<string> RemoteEngines = new(StringComparer.OrdinalIgnoreCase)
    {
        "FEDERATED", "FEDERATEDX", "CONNECT", "SPIDER",
    };

    private readonly IReadOnlyList<Token> _t;
    private readonly int _first;
    private readonly int _end;
    private readonly MySqlTableReader _reader;

    /// <summary>Names of the WITH queries, each with the tokens where the name stands for the query.</summary>
    private readonly List<(string Name, int From, int To)> _ctes = [];
    private readonly List<MySqlSource> _sources = [];

    /// <summary>Indexes of keywords already read as part of the statement's head.</summary>
    private readonly HashSet<int> _read = [];
    private readonly HashSet<SqlPermission> _extra = [];
    private readonly List<string> _targets = [];
    private bool _locking;
    private bool _remote;
    private bool _code;

    public MySqlClassifier(IReadOnlyList<Token> tokens, Chunk chunk)
    {
        _t = tokens;
        _first = chunk.FirstToken;
        _end = chunk.EndToken;
        _reader = new MySqlTableReader(tokens);
    }

    public ClassifiedStatement Classify(string text)
    {
        var verdict = ClassifyHead();
        var kind = verdict.Kind;
        string? rejection = verdict.Rejection;
        if (rejection is null)
        {
            rejection = kind == StatementKind.Ddl ? ReadDdl() : ReadStatement(kind, verdict.MainIndex);
            if (rejection is not null)
            {
                kind = StatementKind.Other;
            }
            else if (_code)
            {
                _extra.Add(SqlPermission.ProceduralCode);
                if (kind == StatementKind.Select)
                {
                    kind = StatementKind.Execute;
                }
            }
        }

        var statement = new SqlStatement
        {
            Text = text,
            Kind = kind,
            HasRowLocking = _locking,
            UsesRemoteObjects = _remote,
            ReferencedObjects = References(),
        };

        return new ClassifiedStatement(statement, rejection, rejection is null ? _extra : null);
    }

    private Verdict ClassifyHead()
    {
        switch (Word(_first))
        {
            case "SELECT":
                return StatementClassifier.Accept(StatementKind.Select, _first);

            case "WITH":
                int main = ReadWith(_first);
                return Word(main) switch
                {
                    "SELECT" => StatementClassifier.Accept(StatementKind.Select, main),
                    "UPDATE" => StatementClassifier.Accept(StatementKind.Update, main),
                    "DELETE" => StatementClassifier.Accept(StatementKind.Delete, main),
                    _ => Reject(transaction: false),
                };

            case "INSERT":
            case "REPLACE":
                return StatementClassifier.Accept(StatementKind.Insert, _first);

            case "UPDATE":
                return StatementClassifier.Accept(StatementKind.Update, _first);

            case "DELETE":
                return StatementClassifier.Accept(StatementKind.Delete, _first);

            case "CALL":
                return StatementClassifier.Accept(StatementKind.Execute, _first);

            case "CREATE":
            case "TRUNCATE":
            case "RENAME":
            case "GRANT":
            case "REVOKE":
                return StatementClassifier.Accept(StatementKind.Ddl, _first);

            case "ALTER":
                return Word(_first + 1) == "INSTANCE"
                    ? Reject(transaction: false)
                    : StatementClassifier.Accept(StatementKind.Ddl, _first);

            case "DROP":
                return Word(_first + 1) == "PREPARE"
                    ? Reject(transaction: false)
                    : StatementClassifier.Accept(StatementKind.Ddl, _first);

            case "BEGIN":
            case "START":
            case "COMMIT":
            case "ROLLBACK":
            case "SAVEPOINT":
            case "RELEASE":
            case "XA":
                return Reject(transaction: true);

            case "SET":
                return Reject(transaction: Word(_first + 1) == "TRANSACTION"
                    || (Word(_first + 1) is "SESSION" or "GLOBAL" && Word(_first + 2) == "TRANSACTION"));

            case "LOCK":
                _locking = true;
                return Reject(transaction: false);

            default:
                // LOAD, HANDLER, DO, SHOW, USE, EXPLAIN, PREPARE/EXECUTE, FLUSH, KILL, DELIMITER, TABLE, VALUES, a
                // statement that starts with '('... and everything else.
                return Reject(transaction: false);
        }
    }

    /// <summary>Reads a SELECT, a write or a CALL. Returns the refusal, or null.</summary>
    private string? ReadStatement(StatementKind kind, int main)
    {
        string? error = kind switch
        {
            StatementKind.Insert => ReadInsertHead(main),
            StatementKind.Update => ReadUpdateHead(main),
            StatementKind.Delete => ReadDeleteHead(main),
            StatementKind.Execute => ReadCallHead(main),
            _ => null,
        };
        if (error is not null)
        {
            return error;
        }

        if (kind == StatementKind.Select)
        {
            _read.Add(main);
        }

        for (int k = _first; k < _end; k++)
        {
            if (_t[k].IsPunctuation('@') && k + 1 < _end && _t[k + 1].Kind is TokenKind.Text or TokenKind.QuotedIdentifier)
            {
                return "Quoted variable names are not supported.";
            }

            if (_t[k].IsPunctuation('('))
            {
                ReadCall(k);
                continue;
            }

            string? word = Word(k);
            if (word is null || _read.Contains(k))
            {
                continue;
            }

            switch (word)
            {
                case "FROM":
                    if (!IsFunctionArgument(k) && _reader.ReadList(k + 1, _end, _sources) < 0)
                    {
                        return CannotRead("FROM");
                    }

                    break;

                case "WITH":
                    if (Word(k + 1) is not ("ROLLUP" or "QUERY") && ReadWith(k) < 0)
                    {
                        return CannotRead("WITH");
                    }

                    break;

                case "FOR":
                    if (Word(k + 1) is "UPDATE" or "SHARE")
                    {
                        _locking = true;
                        _read.Add(k + 1);
                    }
                    else if (Word(k - 1) is not ("INDEX" or "KEY") && !IsFunctionArgument(k))
                    {
                        return CannotRead("FOR");
                    }

                    break;

                case "LOCK":
                    if (Word(k + 1) != "IN")
                    {
                        return CannotRead("LOCK");
                    }

                    _locking = true;
                    break;

                case "ON" when _reader.IsOnDuplicate(k, _end):
                    if (kind != StatementKind.Insert || Word(k + 3) != "UPDATE")
                    {
                        return CannotRead("ON DUPLICATE KEY");
                    }

                    _extra.Add(SqlPermission.Update);
                    _read.Add(k + 3);
                    break;

                case "INTO":
                    return kind == StatementKind.Select
                        ? "SELECT ... INTO is not supported."
                        : CannotRead("INTO");

                case "INSERT" or "REPLACE" when IsOpen(k + 1):
                    break;

                case "TABLE" or "UPDATE" or "DELETE" or "INSERT" or "REPLACE" or "PROCEDURE" or "LOAD" or "CALL" or "OUTFILE"
                    or "DUMPFILE":
                    return CannotRead(word);

                case "RETURNING" when kind != StatementKind.Select && _t[k].Depth == 0:
                    return CannotRead(word);
            }
        }

        return UnreadJoin();
    }

    /// <summary>A JOIN that no table list accounts for: its table would be missing.</summary>
    private string? UnreadJoin()
    {
        for (int k = _first; k < _end; k++)
        {
            string? word = Word(k);
            if ((word == "JOIN" || (word == "STRAIGHT_JOIN" && !IsSelectModifier(k))) && !_reader.Joins.Contains(k))
            {
                return CannotRead(word);
            }
        }

        return null;
    }

    private bool IsSelectModifier(int k)
    {
        while (Word(k) is { } word && SelectModifiers.Contains(word))
        {
            k--;
        }

        return Word(k) == "SELECT";
    }

    /// <summary>INSERT | REPLACE [modifiers] [INTO] table [PARTITION (...)] [(columns)] VALUES | SET | query.</summary>
    private string? ReadInsertHead(int main)
    {
        string verb = _t[main].Upper;
        _read.Add(main);
        int k = main + 1;
        while (Word(k) is "LOW_PRIORITY" or "DELAYED" or "HIGH_PRIORITY" or "IGNORE")
        {
            k++;
        }

        if (Word(k) == "INTO")
        {
            _read.Add(k++);
        }

        string? table = _reader.ReadName(k, _end, out k);
        k = table is null ? -1 : _reader.SkipPartition(k, _end);
        if (k >= 0 && IsOpen(k))
        {
            _reader.ColumnLists.Add(k);
            if (!_reader.IsQueryStart(k + 1, _end) && !IsOpen(k + 1))
            {
                k = SqlTokenizer.SkipGroup(_t, k, _end);
            }
        }

        if (table is null || k < 0 || !(IsOpen(k) || Word(k) is "VALUES" or "VALUE" or "SET" or "SELECT" or "WITH"))
        {
            return CannotRead(verb);
        }

        if (Word(k) is "VALUES" or "VALUE")
        {
            if (!IsOpen(k + 1) && Word(k + 1) != "ROW")
            {
                return CannotRead(verb);
            }

            _reader.ColumnLists.Add(k + 1);
        }

        _targets.Add(table);
        if (verb == "REPLACE")
        {
            _extra.Add(SqlPermission.Delete);
        }

        return null;
    }

    /// <summary>UPDATE [LOW_PRIORITY] [IGNORE] tables SET ...: every table of the list counts as written.</summary>
    private string? ReadUpdateHead(int main)
    {
        _read.Add(main);
        int k = main + 1;
        while (Word(k) is "LOW_PRIORITY" or "IGNORE")
        {
            k++;
        }

        k = _reader.ReadList(k, _end, _sources);
        return k < 0 || Word(k) != "SET" || !_sources.Exists(IsRealTable) ? CannotRead("UPDATE") : null;
    }

    /// <summary>
    /// DELETE FROM t ..., DELETE a, b.* FROM tables ... or DELETE FROM a, b.* USING tables .... Each name before the
    /// table list must be a real table of that list, by its alias or name.
    /// </summary>
    private string? ReadDeleteHead(int main)
    {
        _read.Add(main);
        int k = main + 1;
        while (Word(k) is "LOW_PRIORITY" or "QUICK" or "IGNORE")
        {
            k++;
        }

        bool fromFirst = Word(k) == "FROM";
        int from = k;
        var names = new List<string>();
        int after = ReadDeleteNames(fromFirst ? k + 1 : k, names);
        string separator = fromFirst ? "USING" : "FROM";
        if (after >= 0 && Word(after) == separator)
        {
            if (fromFirst)
            {
                _read.Add(from);
            }

            _read.Add(after);
            if (_reader.ReadList(after + 1, _end, _sources) < 0)
            {
                return CannotRead("DELETE");
            }

            foreach (var name in names)
            {
                var match = _sources.Find(source => Matches(source, name));
                if (match.Table is null || !IsRealTable(match))
                {
                    return StatementClassifier.UnknownTarget(StatementKind.Delete, _first).Rejection;
                }

                _targets.Add(match.Table);
            }

            return null;
        }

        if (!fromFirst)
        {
            return CannotRead("DELETE");
        }

        // One table: the server has no join here.
        _read.Add(from);
        after = _reader.ReadList(from + 1, _end, _sources);
        return after < 0 || _sources is not [{ Table: not null } only] || !IsRealTable(only) ? CannotRead("DELETE") : null;
    }

    /// <summary>"a, db.b, c.*": the index after the names, or -1.</summary>
    private int ReadDeleteNames(int k, List<string> names)
    {
        while (true)
        {
            string? name = _reader.ReadName(k, _end, out k);
            if (name is null)
            {
                return -1;
            }

            names.Add(name);
            if (k + 1 < _end && _t[k].IsPunctuation('.') && _t[k + 1].IsPunctuation('*'))
            {
                k += 2;
            }

            if (k >= _end || !_t[k].IsPunctuation(','))
            {
                return k;
            }

            k++;
        }
    }

    private static bool Matches(MySqlSource source, string name) =>
        source.Alias is { } alias
            ? string.Equals(alias, name, StringComparison.OrdinalIgnoreCase)
            : source.Table is { } table
                && (string.Equals(table, name, StringComparison.OrdinalIgnoreCase)
                    || table.EndsWith("." + name, StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("." + table, StringComparison.OrdinalIgnoreCase));

    private string? ReadCallHead(int main)
    {
        _read.Add(main);
        if (_reader.ReadName(main + 1, _end, out int k) is null || (k < _end && !IsOpen(k)))
        {
            return CannotRead("CALL");
        }

        _reader.ColumnLists.Add(k);
        return null;
    }

    /// <summary>
    /// WITH [RECURSIVE] name [(columns)] AS (query) [, ...]: records the names and where each one is visible, which is
    /// after its own query (inside it too when RECURSIVE) and only up to the end of the group that has the WITH. Elsewhere
    /// the same name is a real table. Returns the index of the main statement, or -1.
    /// </summary>
    private int ReadWith(int with)
    {
        int groupEnd = with + 1;
        while (groupEnd < _end && _t[groupEnd].Depth >= _t[with].Depth)
        {
            groupEnd++;
        }

        bool recursive = Word(with + 1) == "RECURSIVE";
        int k = recursive ? with + 2 : with + 1;
        while (true)
        {
            int nameIndex = k;
            string? name = _reader.ReadName(k, groupEnd, out k);
            if (name is null || k != nameIndex + 1)
            {
                return -1;
            }

            if (IsOpen(k))
            {
                _reader.ColumnLists.Add(k);
                k = SqlTokenizer.SkipGroup(_t, k, groupEnd);
            }

            if (k < 0 || Word(k) != "AS" || !IsOpen(k + 1) || !(_reader.IsQueryStart(k + 2, _end) || IsOpen(k + 2)))
            {
                return -1;
            }

            k = SqlTokenizer.SkipGroup(_t, k + 1, groupEnd);
            if (k < 0)
            {
                return -1;
            }

            _ctes.Add((name, recursive ? nameIndex : k, groupEnd));

            if (k < groupEnd && _t[k].IsPunctuation(','))
            {
                k++;
                continue;
            }

            return k < groupEnd && (Word(k) is not null || IsOpen(k)) ? k : -1;
        }
    }

    /// <summary>The '(' at <paramref name="open"/>: marks the statement as code when it follows the name of an unknown function.</summary>
    private void ReadCall(int open)
    {
        int name = open - 1;
        if (name < _first || !_t[name].IsIdentifier || _reader.ColumnLists.Contains(open))
        {
            return;
        }

        // "AS new (a, b)" and "CAST(x AS DATETIME(6))": an alias or a type.
        if (Word(name - 1) == "AS")
        {
            return;
        }

        if (Word(name) is not { } word || (name > _first && _t[name - 1].IsPunctuation('.')))
        {
            _code = true;
            return;
        }

        if (MySqlFunctions.IsLocking(word))
        {
            _locking = true;
        }

        bool afterParen = name > _first && _t[name - 1].IsPunctuation(')');
        bool syntax = SyntaxBeforeParen.Contains(word)
            || word switch
            {
                "ANY" or "SOME" or "LATERAL" or "EXCEPT" or "INTERSECT" => _reader.IsQueryStart(open + 1, _end) || IsOpen(open + 1),
                "OVER" or "AGAINST" => afterParen,
                "COLUMNS" => _t[name - 1].Kind == TokenKind.Text,
                "OF" => Word(name - 1) == "MEMBER",
                "ROW" => true,
                _ => false,
            };
        if (!syntax && !MySqlFunctions.IsKnown(word, _t[name].End == _t[open].Start))
        {
            _code = true;
        }
    }

    /// <summary>The FROM or FOR at <paramref name="k"/> belongs to EXTRACT(...), TRIM(...) or SUBSTRING(...).</summary>
    private bool IsFunctionArgument(int k)
    {
        int open = k - 1;
        while (open >= _first && _t[open].Depth >= _t[k].Depth)
        {
            open--;
        }

        return open > _first && IsOpen(open) && Word(open - 1) is { } word && FromArguments.Contains(word)
            && !_reader.IsQueryStart(open + 1, _end);
    }

    /// <summary>Reads a DDL statement: the objects it names and the tables its query or one-statement body uses.</summary>
    private string? ReadDdl()
    {
        string head = _t[_first].Upper;
        return head switch
        {
            "GRANT" or "REVOKE" => ReadGrant(),
            "RENAME" => ReadRename(),
            "TRUNCATE" => ReadNames(Word(_first + 1) == "TABLE" ? _first + 2 : _first + 1, _t[_first].Upper),
            _ => ReadDefinition(head),
        };
    }

    private string? ReadDefinition(string head)
    {
        int k = _first + 1;
        while (k < _end && !(Word(k) is { } word && DdlObjects.Contains(word) && !IsAccountPart(k)))
        {
            k++;
        }

        if (k >= _end)
        {
            return CannotRead(head);
        }

        string type = _t[k].Upper;
        int afterName = SkipIfExists(k + 1);
        switch (type)
        {
            case "SERVER":
                _remote = true;
                return null;

            case "USER" or "ROLE" or "TABLESPACE":
                return null;

            case "DATABASE" or "SCHEMA":
                if (_reader.ReadName(afterName, _end, out _) is { } database)
                {
                    _targets.Add(database + ".*");
                }

                return null;

            case "TABLE" or "VIEW" or "SEQUENCE":
                if (ReadNames(afterName, head) is { } error)
                {
                    return error;
                }

                _read.Add(k);
                _reader.ReadName(afterName, _end, out afterName);
                int like = IsOpen(afterName) ? afterName + 1 : afterName;
                if (Word(like) == "LIKE" && ReadNames(like + 1, head) is { } likeError)
                {
                    return likeError;
                }

                break;

            case "INDEX" or "TRIGGER" when !(type == "TRIGGER" && head == "DROP"):
                int on = k + 1;
                while (on < _end && Word(on) != "ON")
                {
                    on++;
                }

                if (ReadNames(on + 1, head) is { } onError)
                {
                    return onError;
                }

                break;
        }

        if (type is "PROCEDURE" or "FUNCTION" or "TRIGGER" or "EVENT")
        {
            for (int j = k + 1; j < _end; j++)
            {
                if (Word(j) == "BEGIN" && !IsAccountPart(j))
                {
                    return $"{head} {type} with a BEGIN ... END body is not supported.";
                }

                if (Word(j) == "SONAME")
                {
                    return "Loadable functions are not supported.";
                }
            }
        }

        return ReadDefinitionBody(head, k + 1);
    }

    /// <summary>What a definition can name after its own object: foreign keys, new names, the tables of its query or body.</summary>
    private string? ReadDefinitionBody(string head, int start)
    {
        for (int k = start; k < _end; k++)
        {
            string? word = Word(k);
            if (word is null || _read.Contains(k))
            {
                continue;
            }

            string? previous = Word(k - 1);
            string? error = null;
            switch (word)
            {
                case "TABLE" or "REFERENCES":
                    error = ReadNames(SkipIfExists(k + 1), head);
                    break;

                case "RENAME" when Word(k + 1) is not ("COLUMN" or "INDEX" or "KEY"):
                    int name = Word(k + 1) is "TO" or "AS" || (k + 1 < _end && _t[k + 1].IsPunctuation('=')) ? k + 2 : k + 1;
                    error = ReadNames(name, head);
                    break;

                case "UNION" when !(Word(k + 1) is "ALL" or "DISTINCT" or "SELECT" or "WITH" or "VALUES" or "TABLE")
                    && !(IsOpen(k + 1) && (_reader.IsQueryStart(k + 2, _end) || IsOpen(k + 2))):
                    return CannotRead("UNION");

                case "ENGINE":
                    int engine = k + 1 < _end && _t[k + 1].IsPunctuation('=') ? k + 2 : k + 1;
                    _remote |= engine < _end && RemoteEngines.Contains(_t[engine].Value.Trim('\'', '"', '`'));
                    break;

                case "CONNECTION" when k + 1 < _end && (_t[k + 1].IsPunctuation('=') || _t[k + 1].Kind == TokenKind.Text):
                    _remote = true;
                    break;

                case "OUTFILE" or "DUMPFILE" or "LOAD" or "HANDLER":
                    return CannotRead(word);

                case "WITH":
                    // A WITH that is not a query: WITH ROLLUP, WITH CHECK OPTION, WITH PARSER, WITH TABLE...
                    if (Word(k + 1) is not ("ROLLUP" or "QUERY" or "CHECK" or "CASCADED" or "LOCAL" or "PARSER" or "TABLE"
                            or "VALIDATION" or "SYSTEM")
                        && ReadWith(k) < 0)
                    {
                        return CannotRead("WITH");
                    }

                    break;

                case "FROM":
                    if (!IsFunctionArgument(k) && _reader.ReadList(k + 1, _end, _sources) < 0)
                    {
                        return CannotRead("FROM");
                    }

                    break;

                case "UPDATE" when previous is not ("ON" or "BEFORE" or "AFTER" or "FOR" or "KEY"):
                    int tables = k + 1;
                    while (Word(tables) is "LOW_PRIORITY" or "IGNORE")
                    {
                        tables++;
                    }

                    if (_reader.ReadList(tables, _end, _sources) < 0)
                    {
                        return CannotRead("UPDATE");
                    }

                    break;

                case "INSERT" or "REPLACE" when previous is not ("BEFORE" or "AFTER" or "OR") && !IsOpen(k + 1):
                    int target = k + 1;
                    while (Word(target) is "LOW_PRIORITY" or "DELAYED" or "HIGH_PRIORITY" or "IGNORE" or "INTO")
                    {
                        target++;
                    }

                    if (Word(target) is not ("SELECT" or "WITH" or "AS"))
                    {
                        error = ReadNames(target, head); // CREATE TABLE t REPLACE SELECT ... has no table here
                    }

                    break;
            }

            if (error is not null)
            {
                return error;
            }
        }

        return UnreadJoin();
    }

    /// <summary>GRANT ... ON [TABLE | FUNCTION | PROCEDURE] name | db.* | *.*; roles and PROXY name no table.</summary>
    private string? ReadGrant()
    {
        int k = _first + 1;
        while (k < _end && Word(k) != "ON")
        {
            k++;
        }

        k++;
        if (Word(k) is "FUNCTION" or "PROCEDURE")
        {
            return null;
        }

        if (Word(k) == "TABLE")
        {
            k++;
        }

        if (k >= _end || !_t[k].IsIdentifier || (k + 1 < _end && _t[k + 1].IsPunctuation('@')))
        {
            return null;
        }

        if (k + 2 < _end && _t[k + 1].IsPunctuation('.') && _t[k + 2].IsPunctuation('*'))
        {
            _targets.Add(ReferenceCollector.NormalizeIdentifier(_t[k], DatabaseKind.MySql) + ".*");
            return null;
        }

        return ReadNames(k, _t[_first].Upper);
    }

    /// <summary>RENAME TABLE a TO b [, c TO d].</summary>
    private string? ReadRename()
    {
        if (Word(_first + 1) == "USER")
        {
            return null;
        }

        if (Word(_first + 1) is not ("TABLE" or "TABLES"))
        {
            return CannotRead("RENAME");
        }

        int k = SkipIfExists(_first + 2);
        while (true)
        {
            string? from = _reader.ReadName(k, _end, out k);
            string? to = Word(k) == "TO" ? _reader.ReadName(k + 1, _end, out k) : null;
            if (from is null || to is null)
            {
                return CannotRead("RENAME");
            }

            _targets.Add(from);
            _targets.Add(to);
            if (k >= _end)
            {
                return null;
            }

            if (!_t[k++].IsPunctuation(','))
            {
                return CannotRead("RENAME");
            }
        }
    }

    /// <summary>Adds the names of "a, b, db.c"; refuses the statement when there is none.</summary>
    private string? ReadNames(int k, string statement)
    {
        while (true)
        {
            string? name = _reader.ReadName(k, _end, out k);
            if (name is null)
            {
                return CannotRead(statement);
            }

            _targets.Add(name);
            if (k + 1 >= _end || !_t[k].IsPunctuation(',') || !_t[k + 1].IsIdentifier || !IsNameList(statement))
            {
                return null;
            }

            k++;
        }
    }

    /// <summary>Only DROP names several objects; "ALTER TABLE a ENGINE = x, ADD ..." has other things after a comma.</summary>
    private static bool IsNameList(string statement) => statement == "DROP";

    private int SkipIfExists(int k)
    {
        while (Word(k) is "IF" or "NOT" or "EXISTS")
        {
            k++;
        }

        return k;
    }

    /// <summary>The user of DEFINER = user@host, whatever word it is.</summary>
    private bool IsAccountPart(int k) =>
        _t[k - 1].IsPunctuation('=') || (k + 1 < _end && _t[k + 1].IsPunctuation('@'));

    /// <summary>The written tables first, then the others in the order they appear; WITH queries are left out where they are visible.</summary>
    private List<string> References()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in _targets)
        {
            if (seen.Add(target))
            {
                result.Add(target);
            }
        }

        foreach (var source in _sources.OrderBy(source => source.Index))
        {
            if (IsRealTable(source) && seen.Add(source.Table!))
            {
                result.Add(source.Table!);
            }
        }

        return result;
    }

    private bool IsRealTable(MySqlSource source) =>
        source.Table is { } table && !_ctes.Exists(cte => cte.Name == table && source.Index >= cte.From && source.Index < cte.To);

    private string? Word(int k) => _reader.Keyword(k, _end);

    private bool IsOpen(int k) => k >= 0 && k < _end && _t[k].IsPunctuation('(');

    private static string CannotRead(string clause) =>
        $"Could not read the tables of {clause}: write the statement in a simpler form.";

    private Verdict Reject(bool transaction) => StatementClassifier.Reject(_t, _first, _end, transaction);
}

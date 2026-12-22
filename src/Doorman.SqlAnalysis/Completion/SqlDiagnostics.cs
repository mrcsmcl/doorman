using Doorman.Core;

namespace Doorman.SqlAnalysis.Completion;

/// <summary>
/// What to underline in a text: what the tokenizer cannot read, and tables that do not exist. A false alarm is worse than a
/// missed one, so a table is only reported from a well-formed SELECT, INSERT, UPDATE, DELETE or MERGE, when its name can
/// only be a table of this database and the catalog has everything of the schema. Never throws for bad input.
/// </summary>
public static class SqlDiagnostics
{
    /// <summary>Problems in one answer.</summary>
    public const int MaxProblems = 50;

    /// <summary>These change where names are looked for.</summary>
    private static readonly HashSet<string> ChangesNames = new(StringComparer.Ordinal)
    {
        "SEARCH_PATH", "CURRENT_SCHEMA", "USE", "SETUSER", "SET_CONFIG", "EXECUTE_AS",
    };

    /// <param name="catalog">Null: only the syntax is looked at.</param>
    /// <param name="skipWrites">Leaves the tables of INSERT, UPDATE, DELETE and MERGE alone (another user runs them).</param>
    public static IReadOnlyList<SqlProblem> Check(string sql, DatabaseKind dialect, SqlCatalog? catalog, bool skipWrites = false)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (sql.Length > SqlCompletion.MaxTextLength || SqlVocabulary.For(dialect) is not { } vocabulary)
        {
            return [];
        }

        var read = TolerantSql.Read(sql, dialect);
        if (read.Problems.Count > 0 || read.HasUnread || catalog is null)
        {
            return read.Problems.Take(MaxProblems).ToArray();
        }

        try
        {
            return new Walk(read, vocabulary, catalog, skipWrites).Run();
        }
        catch (SqlSyntaxException)
        {
            return []; // the splitter could not separate the statements
        }
    }

    private sealed class Walk(TolerantSql read, SqlVocabulary vocabulary, SqlCatalog catalog, bool skipWrites)
    {
        private readonly List<Token> _t = read.Tokens;
        private readonly ScopeReader _reader = new(read);
        private readonly List<SqlProblem> _problems = [];
        private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The tables the analyzer read in the statement being checked; null when it is not asked (only MySQL is).</summary>
        private HashSet<string>? _references;

        public IReadOnlyList<SqlProblem> Run()
        {
            for (var k = 0; k < _t.Count; k++)
            {
                if (_t[k].Kind == TokenKind.Word && (ChangesNames.Contains(_t[k].Upper) || IsMySqlCall(k)) && !IsIndexHint(k))
                {
                    return [];
                }
            }

            FindCreated();
            foreach (var chunk in StatementSplitter.Split(read.Text, _t, read.Dialect))
            {
                if (chunk.IsEmpty || chunk.Kind != ChunkKind.Plain || !IsChecked(chunk))
                {
                    continue;
                }

                // One statement for both readers, or the text is not as simple as it looks.
                var statement = _reader.StatementAt(_t[chunk.FirstToken].Start + 1);
                if (statement == (chunk.FirstToken, chunk.EndToken))
                {
                    CheckStatement(statement);
                }
            }

            return _problems;
        }

        /// <summary>MySQL: FROM t USE INDEX (...).</summary>
        private bool IsIndexHint(int k) =>
            read.Dialect == DatabaseKind.MySql && _t[k].IsWord("USE")
            && (_reader.IsWordAt(k + 1, _t.Count, "INDEX") || _reader.IsWordAt(k + 1, _t.Count, "KEY"));

        /// <summary>MySQL: a procedure often leaves its result in a temporary table, which only its own session sees.</summary>
        private bool IsMySqlCall(int k) =>
            read.Dialect == DatabaseKind.MySql && _t[k].IsWord("CALL") && (k == 0 || _t[k - 1].Kind == TokenKind.Semicolon);

        private bool IsChecked(Chunk chunk)
        {
            var text = read.Text[chunk.TextStart..chunk.TextEnd].Trim();
            var tokens = _t;
            if (read.Dialect == DatabaseKind.MySql)
            {
                // These tokens are not the ones the classifier knows (@name is one word here).
                tokens = SqlTokenizer.Tokenize(text, read.Dialect);
                chunk = new Chunk(0, tokens.Count, 0, text.Length, ChunkKind.Plain);
            }

            var classified = StatementClassifier.Classify(text, tokens, chunk, read.Dialect);
            _references = read.Dialect == DatabaseKind.MySql
                ? new HashSet<string>(classified.Statement.ReferencedObjects, StringComparer.OrdinalIgnoreCase)
                : null;
            return classified.Rejection is null && (classified.Statement.Kind == StatementKind.Select
                || (!skipWrites && classified.Statement.Kind is StatementKind.Insert or StatementKind.Update or StatementKind.Delete or StatementKind.Merge));
        }

        /// <summary>Last names after CREATE ... and INTO anywhere in the text: they may exist by the time a later statement runs.</summary>
        private void FindCreated()
        {
            for (var k = 0; k < _t.Count; k++)
            {
                if (!_t[k].IsWord("CREATE") && !_t[k].IsWord("INTO") && !_t[k].IsWord("RENAME"))
                {
                    continue;
                }

                // CREATE [words] schema.name: every identifier up to the first thing that is not one.
                var last = _t[k].IsWord("INTO") && _reader.StatementAt(_t[k].Start + 1) is var statement
                    && _t[statement.First].Upper is "INSERT" or "MERGE" or "REPLACE" ? k : Math.Min(k + 12, _t.Count - 1);

                // MySQL: RENAME TABLE a TO b, c TO d
                var isList = read.Dialect == DatabaseKind.MySql && _t[k].IsWord("RENAME");
                last = isList ? _t.Count - 1 : last;
                for (var i = k + 1; i <= last && (_t[i].IsIdentifier || _t[i].IsPunctuation('.') || (isList && _t[i].IsPunctuation(','))); i++)
                {
                    if (_t[i].IsIdentifier)
                    {
                        _created.Add(_reader.Normalize(_t[i]));
                    }
                }
            }
        }

        private void CheckStatement((int First, int End) statement)
        {
            var regions = new List<Region> { new(statement.First, statement.End, 0) };
            for (var k = statement.First; k < statement.End; k++)
            {
                if (_t[k].IsPunctuation('(') && k + 1 < statement.End && (_t[k + 1].IsWord("SELECT") || _t[k + 1].IsWord("WITH")))
                {
                    regions.Add(new Region(k + 1, _reader.Close(k, statement.End), _reader.Depth(k) + 1));
                }
            }

            var ctes = new HashSet<string>(regions.SelectMany(_reader.Ctes).Select(cte => cte.Name), StringComparer.OrdinalIgnoreCase);
            var sources = regions.SelectMany(_reader.Branches).SelectMany(_reader.Sources).ToList();
            var aliases = new HashSet<string>(sources.Select(source => source.Alias).OfType<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var source in sources.DistinctBy(source => source.Start).OrderBy(source => source.Start))
            {
                if (_problems.Count >= MaxProblems)
                {
                    return;
                }

                if (source.Parts.Count is 1 or 2 && !source.IsFunction && !source.IsRemote && !IsSpecial(source)
                    && !(source.Parts.Count == 1 && (ctes.Contains(source.Parts[0]) || aliases.Contains(source.Parts[0])))
                    && !_created.Contains(source.Parts[^1])
                    && _references?.Contains(string.Join('.', source.Parts)) != false
                    && catalog.Judge(source.Parts) == SqlNameVerdict.Missing)
                {
                    _problems.Add(new SqlProblem(SqlProblemKind.UnknownTable, source.Start, source.End, source.Written, source.Parts));
                }
            }
        }

        /// <summary>Names that are not in the lists of tables although they work.</summary>
        private bool IsSpecial(ScopeSource source)
        {
            var name = source.Parts[^1];
            if (source.Parts.Any(part => part.Length == 0) || source.Written.Any(char.IsWhiteSpace) || _t[source.FirstToken].Value[0] is '#' or '@')
            {
                return true;
            }

            if (read.Dialect == DatabaseKind.MySql && IsSequenceTable(name))
            {
                return true;
            }

            if (source.Parts.Count > 1)
            {
                return false;
            }

            return read.Dialect switch
            {
                DatabaseKind.Oracle => name.Equals("DUAL", StringComparison.OrdinalIgnoreCase) || name.Contains('$', StringComparison.Ordinal)
                    || StartsWith(name, "ALL_", "USER_", "DBA_", "CDB_", "NLS_", "SESSION_", "ROLE_"),
                DatabaseKind.SqlServer => StartsWith(name, "sys", "inserted", "deleted"),
                DatabaseKind.PostgreSql => StartsWith(name, "pg_", "excluded", "current_", "session_user", "localtime"),
                DatabaseKind.MySql => name.Equals("DUAL", StringComparison.OrdinalIgnoreCase),
                _ => true,
            } || (vocabulary.IsReserved(name) && !vocabulary.IsNameQuote(source.Written[0]));
        }

        /// <summary>MariaDB: seq_1_to_10 and seq_1_to_10_step_2 are tables made on the spot, in no list.</summary>
        private static bool IsSequenceTable(string name)
        {
            var parts = name.Split('_');
            return parts.Length is 4 or 6 && parts[0].Equals("seq", StringComparison.OrdinalIgnoreCase)
                && parts[2].Equals("to", StringComparison.OrdinalIgnoreCase)
                && parts[1].All(char.IsAsciiDigit) && parts[3].All(char.IsAsciiDigit);
        }

        private static bool StartsWith(string name, params string[] starts) =>
            Array.Exists(starts, start => name.StartsWith(start, StringComparison.OrdinalIgnoreCase));
    }
}

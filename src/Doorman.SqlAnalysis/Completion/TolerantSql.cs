using Doorman.Core;

namespace Doorman.SqlAnalysis.Completion;

/// <summary>What is wrong with the text, for the marks in the editor (the app has the words).</summary>
public enum SqlProblemKind
{
    /// <summary>A quote opened and never closed.</summary>
    OpenString,

    /// <summary>A quoted name opened and never closed.</summary>
    OpenIdentifier,

    /// <summary>A block comment opened and never closed.</summary>
    OpenComment,

    /// <summary>'(' without its ')'.</summary>
    OpenParenthesis,

    /// <summary>')' without its '('.</summary>
    ExtraParenthesis,

    /// <summary>A character the dialect does not have.</summary>
    UnexpectedCharacter,

    /// <summary>The table or view does not exist.</summary>
    UnknownTable,
}

/// <summary>A place to mark: [<paramref name="Start"/>, <paramref name="End"/>) of the text.</summary>
/// <param name="Name">The name as written, for <see cref="SqlProblemKind.UnknownTable"/>.</param>
/// <param name="Parts">The same name as the database stores it, one string per part.</param>
public sealed record SqlProblem(SqlProblemKind Kind, int Start, int End, string? Name = null, IReadOnlyList<string>? Parts = null);

/// <summary>
/// The dialect's own tokens of a text that may be half typed. <see cref="SqlTokenizer"/> stops at what it cannot read; this
/// notes it, steps over it (an open string ends with its line, an open comment with the text) and goes on.
/// </summary>
internal sealed class TolerantSql
{
    /// <summary>Stops after this many problems: the rest of the text is then not read.</summary>
    private const int MaxProblems = 50;

    /// <summary>Stops after stepping over this many places, marked or not.</summary>
    private const int MaxSteps = 1_000;

    private readonly string _sql;
    private readonly DatabaseKind _dialect;

    /// <summary>Ranges (start, end] where nothing is code: open strings and comments.</summary>
    private readonly List<(int Start, int End)> _dead = [];

    /// <summary>A ';' came with a '(' still open.</summary>
    private bool _unbalanced;

    private TolerantSql(string sql, DatabaseKind dialect)
    {
        _sql = sql;
        _dialect = dialect;
    }

    public string Text => _sql;

    public DatabaseKind Dialect => _dialect;

    public List<Token> Tokens { get; } = [];

    /// <summary>What <see cref="SqlTokenizer.Tokenize"/> would refuse, in order of place. Empty: the text is well formed.</summary>
    public List<SqlProblem> Problems { get; } = [];

    /// <summary>
    /// The engine may accept something that was stepped over (an executable comment, an optimizer hint, ':='...): it is not
    /// marked, and nothing should be concluded from the rest of the text.
    /// </summary>
    public bool HasUnread { get; private set; }

    public static TolerantSql Read(string sql, DatabaseKind dialect)
    {
        var read = new TolerantSql(sql, dialect);
        var i = 0;
        var depth = 0;
        var steps = 0;
        while (true)
        {
            try
            {
                SqlTokenizer.Scan(sql, dialect, read.Tokens, ref i, ref depth);
                break;
            }
            catch (SqlSyntaxException)
            {
                if (read.Problems.Count >= MaxProblems || i >= sql.Length || ++steps > MaxSteps)
                {
                    read.HasUnread = true;
                    read._dead.Add((i, sql.Length));
                    break;
                }

                i = read.StepOver(i, ref depth);
            }
        }

        if (depth != 0 || read._unbalanced || read.Problems.Exists(problem => problem.Kind == SqlProblemKind.ExtraParenthesis))
        {
            read.FindParentheses();
        }

        if (dialect == DatabaseKind.MySql)
        {
            read.JoinNames();
        }

        return read;
    }

    /// <summary>True when <paramref name="offset"/> is inside a string or a comment.</summary>
    public bool IsInTextOrComment(int offset)
    {
        foreach (var (start, end) in _dead)
        {
            if (offset > start && offset <= end)
            {
                return true;
            }
        }

        var gap = 0;
        var before = LastTokenStartingBefore(offset);
        if (before >= 0)
        {
            var token = Tokens[before];
            if (offset < token.End)
            {
                return token.Kind == TokenKind.Text;
            }

            gap = token.End;
        }

        // What was stepped over without being a token (a hint) cannot be read again.
        foreach (var (_, end) in _dead)
        {
            if (end < offset)
            {
                gap = Math.Max(gap, end + 1);
            }
        }

        if (_sql.AsSpan(gap, offset - gap).IsWhiteSpace())
        {
            return false;
        }

        // Comments are not tokens. Whatever the dialect calls a comment swallows a word put at its end.
        try
        {
            var probe = SqlTokenizer.Tokenize(_sql[gap..offset] + " x", _dialect);
            return probe.Count == 0 || !probe[^1].IsWord("X");
        }
        catch (SqlSyntaxException)
        {
            return true;
        }
    }

    /// <summary>Index of the last token that starts before <paramref name="offset"/>, or -1.</summary>
    private int LastTokenStartingBefore(int offset)
    {
        int low = 0, high = Tokens.Count - 1, found = -1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (Tokens[middle].Start < offset)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found;
    }

    /// <summary>Notes the problem at <paramref name="start"/> and returns where to go on.</summary>
    private int StepOver(int start, ref int depth)
    {
        var c = _sql[start];
        if (c == ')')
        {
            Tokens.Add(new Token(TokenKind.Punctuation, ")", ")", start, start + 1, 0));
            Problems.Add(new SqlProblem(SqlProblemKind.ExtraParenthesis, start, start + 1));
            return start + 1;
        }

        if (_dialect == DatabaseKind.MySql && StepOverMySql(start, ref depth) is { } next)
        {
            return next;
        }

        if (c == '/')
        {
            Problems.Add(new SqlProblem(SqlProblemKind.OpenComment, start, Math.Min(start + 2, _sql.Length)));
            _dead.Add((start, _sql.Length));
            return _sql.Length;
        }

        var line = EndOfLine(start);
        var vocabulary = SqlVocabulary.For(_dialect);
        if (vocabulary is not null && vocabulary.IsNameQuote(c))
        {
            Problems.Add(new SqlProblem(SqlProblemKind.OpenIdentifier, start, start + 1));

            // The name goes as far as a plain one would: what is typed after the quote is the name.
            var end = start + 1;
            while (end < line && (char.IsLetterOrDigit(_sql[end]) || _sql[end] is '_' or '$'
                || (_sql[end] == '#' && _dialect != DatabaseKind.MySql)))
            {
                end++;
            }

            var value = c + _sql[(start + 1)..end] + (c == '[' ? ']' : c);
            Tokens.Add(new Token(c == '[' ? TokenKind.BracketIdentifier : TokenKind.QuotedIdentifier, value, value, start, end, depth));
            return end;
        }

        // A string, whatever its prefix (E'..., q'[..., $tag$...), or a '$' that starts nothing.
        var quote = c is '\'' or '"' or '$' ? start : _sql.IndexOf('\'', start);
        if (c == '$' && (start + 1 >= _sql.Length || _sql.IndexOf('$', start + 1, line - start - 1) < 0))
        {
            Problems.Add(new SqlProblem(SqlProblemKind.UnexpectedCharacter, start, start + 1));
            return start + 1;
        }

        Problems.Add(new SqlProblem(SqlProblemKind.OpenString, start, Math.Min(Math.Max(quote, start) + 1, _sql.Length)));
        _dead.Add((start, line));
        Tokens.Add(new Token(TokenKind.Text, _sql[start..line], _sql[start..line], start, line, depth));
        return line;
    }

    /// <summary>
    /// What only the MySQL tokenizer refuses. Null: an open string, name or comment, as in the other dialects. A mark is only
    /// for a character that means nothing there; what the server may accept is noted in <see cref="HasUnread"/>.
    /// </summary>
    private int? StepOverMySql(int start, ref int depth)
    {
        var c = _sql[start];
        var next = start + 1 < _sql.Length ? _sql[start + 1] : '\0';
        switch (c)
        {
            case ';':
                depth = 0;
                _unbalanced = true;
                return Add(TokenKind.Semicolon, start + 1, depth);

            case '\'' or '"':
            case 'N' or 'n' or 'X' or 'x' or 'B' or 'b' when next == '\'':
                return null;

            case '/':
                var close = _sql.IndexOf("*/", start + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    return null;
                }

                HasUnread = true;
                _dead.Add((start, close + 1));
                return close + 2;

            case '`':
                // Closed: an empty name (what the editor leaves when it adds the closing quote) or one with a refused letter.
                var end = start + 1;
                while (end < _sql.Length && (_sql[end] != '`' || (end > start + 1 && end + 1 < _sql.Length && _sql[end + 1] == '`')))
                {
                    end += _sql[end] == '`' ? 2 : 1;
                }

                if (end >= _sql.Length)
                {
                    return null;
                }

                HasUnread = true;
                return Add(TokenKind.QuotedIdentifier, end + 1, depth);

            case '?' or '@' or '$' or '{' or '}' or '\\' or < ' ' or '\x7F':
                Problems.Add(new SqlProblem(SqlProblemKind.UnexpectedCharacter, start, start + 1));
                return Add(c == '?' ? TokenKind.Parameter : c == '@' ? TokenKind.Word : TokenKind.Punctuation, start + 1, depth);

            case ':' or '-' or '.':
                HasUnread = true;
                return Add(TokenKind.Punctuation, start + 1, depth);
        }

        // An unfinished number (1.5e) or a name with a letter that is refused.
        HasUnread = true;
        var isNumber = char.IsAsciiDigit(c);
        var last = start + 1;
        while (last < _sql.Length && (char.IsAsciiLetterOrDigit(_sql[last]) || _sql[last] is '_' or '$' or > '\x7F' || (isNumber && _sql[last] == '.')))
        {
            last++;
        }

        return Add(isNumber ? TokenKind.Number : TokenKind.Word, last, depth);

        int Add(TokenKind kind, int end, int depth)
        {
            var value = _sql[start..end];
            Tokens.Add(new Token(kind, value, kind == TokenKind.Word ? SqlTokenizer.AsciiUpper(value) : value, start, end, depth));
            return end;
        }
    }

    /// <summary>
    /// MySQL's tokenizer leaves '@' apart from the name of the variable, and any word right after "name." is a name, reserved
    /// or not. Here @name and @@name become one word, as in T-SQL, and a word after a dot is never a keyword (no upper case).
    /// </summary>
    private void JoinNames()
    {
        var count = 0;
        for (var k = 0; k < Tokens.Count; k++)
        {
            var token = Tokens[k];
            if (token.IsPunctuation('@'))
            {
                var last = k;
                while (last + 1 < Tokens.Count && Tokens[last].IsPunctuation('@') && Tokens[last + 1].Start == Tokens[last].End
                    && (Tokens[last + 1].IsPunctuation('@') || Tokens[last + 1].Kind == TokenKind.Word))
                {
                    last++;
                }

                if (Tokens[last].Kind == TokenKind.Word)
                {
                    var value = _sql[token.Start..Tokens[last].End];
                    token = new Token(TokenKind.Word, value, SqlTokenizer.AsciiUpper(value), token.Start, Tokens[last].End, token.Depth);
                    k = last;
                }
            }
            else if (token.Kind == TokenKind.Word && count > 1 && Tokens[count - 1].IsPunctuation('.') && Tokens[count - 1].End == token.Start
                && Tokens[count - 2].IsIdentifier && Tokens[count - 2].End == Tokens[count - 1].Start)
            {
                token = token with { Upper = "" };
            }

            Tokens[count++] = token;
        }

        Tokens.RemoveRange(count, Tokens.Count - count);
    }

    private int EndOfLine(int start)
    {
        var end = _sql.AsSpan(start).IndexOfAny('\r', '\n');
        return end < 0 ? _sql.Length : start + end;
    }

    /// <summary>Marks each '(' left open. A ';' ends its statement, so a later statement is not blamed for it.</summary>
    private void FindParentheses()
    {
        var open = new Stack<Token>();
        void Report()
        {
            while (open.TryPop(out var token) && Problems.Count < MaxProblems)
            {
                Problems.Add(new SqlProblem(SqlProblemKind.OpenParenthesis, token.Start, token.End));
            }

            open.Clear();
        }

        Problems.RemoveAll(problem => problem.Kind == SqlProblemKind.ExtraParenthesis);
        foreach (var token in Tokens)
        {
            if (token.IsPunctuation('('))
            {
                open.Push(token);
            }
            else if (token.IsPunctuation(')') && !open.TryPop(out _) && Problems.Count < MaxProblems)
            {
                Problems.Add(new SqlProblem(SqlProblemKind.ExtraParenthesis, token.Start, token.End));
            }
            else if (token.Kind == TokenKind.Semicolon)
            {
                Report();
            }
        }

        Report();
        Problems.Sort((a, b) => a.Start.CompareTo(b.Start));
    }
}

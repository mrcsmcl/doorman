using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>Kinds of lexical tokens produced by <see cref="SqlTokenizer"/>.</summary>
internal enum TokenKind
{
    Word,
    Number,
    Text,
    QuotedIdentifier,
    BracketIdentifier,
    Punctuation,
    Semicolon,

    /// <summary>PostgreSQL positional parameter ($1, $2...).</summary>
    Parameter,
}

/// <summary>
/// A lexical token. <see cref="Depth"/> is the parenthesis depth at the token: a '(' and its matching ')'
/// share the outer depth, and everything between them is one level deeper.
/// </summary>
internal readonly record struct Token(TokenKind Kind, string Value, string Upper, int Start, int End, int Depth)
{
    public bool IsWord(string upper) => Kind == TokenKind.Word && Upper == upper;

    public bool IsPunctuation(char c) => Kind == TokenKind.Punctuation && Value[0] == c;

    public bool IsIdentifier => Kind is TokenKind.Word or TokenKind.QuotedIdentifier or TokenKind.BracketIdentifier;
}

/// <summary>Thrown for SQL that cannot be tokenized or split. Converted into a ParseError result.</summary>
internal sealed class SqlSyntaxException(string message) : Exception(message);

/// <summary>
/// Hand-written tokenizer for Oracle, SQL Server and PostgreSQL. Comments and whitespace are skipped. PostgreSQL
/// follows the server's lexer: nested block comments, line comments that end at CR or LF, E'' strings with
/// backslash escapes, dollar-quoted strings ($$...$$, $tag$...$tag$) and $n parameters. SQL Server also nests block
/// comments and ends a line comment at CR. A place where the server may split the text in another way is refused:
/// a comment or a word read differently here would hide the tables after it. MySQL has its own tokenizer.
/// </summary>
internal static class SqlTokenizer
{
    /// <summary>Deepest parentheses accepted: the readers above are recursive, and a stack overflow cannot be caught.</summary>
    internal const int MaxDepth = 500;

    /// <summary>Splits the SQL into tokens. Throws <see cref="SqlSyntaxException"/> for unterminated text.</summary>
    public static List<Token> Tokenize(string sql, DatabaseKind dialect)
    {
        if (dialect == DatabaseKind.MySql)
        {
            return MySqlTokenizer.Tokenize(sql);
        }

        var tokens = new List<Token>();
        int depth = 0;
        int i = 0;
        Scan(sql, dialect, tokens, ref i, ref depth);
        if (depth != 0)
        {
            throw new SqlSyntaxException("Unbalanced parentheses.");
        }

        return tokens;
    }

    /// <summary>
    /// Adds the tokens from <paramref name="i"/> on. When it throws, <paramref name="i"/> is the start of what could not be
    /// read and <paramref name="tokens"/> holds everything before it, so a tolerant reader can go on from there.
    /// </summary>
    internal static void Scan(string sql, DatabaseKind dialect, List<Token> tokens, ref int i, ref int depth)
    {
        if (dialect == DatabaseKind.MySql)
        {
            MySqlTokenizer.Scan(sql, tokens, ref i, ref depth);
            return;
        }

        int n = sql.Length;

        while (i < n)
        {
            char c = sql[i];

            if (IsBlank(c, dialect))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                // PostgreSQL and SQL Server end a line comment at CR as well as at LF. Oracle is not known to, so a CR
                // alone inside a comment is refused there: what follows it could be code.
                int eol = sql.IndexOfAny(['\n', '\r'], i);
                if (dialect == DatabaseKind.Oracle && eol >= 0 && eol + 1 < n && sql[eol] == '\r' && sql[eol + 1] != '\n')
                {
                    throw new SqlSyntaxException("A line comment has a carriage return without a line feed.");
                }

                i = eol < 0 ? n : eol + 1;
                continue;
            }

            if (c == '/' && i + 1 < n && sql[i + 1] == '*' && dialect is DatabaseKind.PostgreSql or DatabaseKind.SqlServer)
            {
                i = SkipNestedComment(sql, i);
                continue;
            }

            if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                int close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    throw new SqlSyntaxException("Unterminated block comment.");
                }

                i = close + 2;
                continue;
            }

            int start = i;

            if (c == '\'')
            {
                i = ScanDelimited(sql, i + 1, '\'', "Unterminated string literal.");
                tokens.Add(Make(TokenKind.Text, sql, start, i, depth));
                continue;
            }

            if (c == '"')
            {
                i = ScanDelimited(sql, i + 1, '"', "Unterminated quoted identifier.");
                tokens.Add(Make(TokenKind.QuotedIdentifier, sql, start, i, depth));
                continue;
            }

            if (c == '[' && dialect == DatabaseKind.SqlServer)
            {
                i = ScanDelimited(sql, i + 1, ']', "Unterminated bracketed identifier.");
                tokens.Add(Make(TokenKind.BracketIdentifier, sql, start, i, depth));
                continue;
            }

            if (c == '$' && dialect == DatabaseKind.PostgreSql)
            {
                i = ScanDollar(sql, i, out var dollarKind);
                tokens.Add(Make(dollarKind, sql, start, i, depth));
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                i = ScanNumber(sql, i, dialect);
                tokens.Add(Make(TokenKind.Number, sql, start, i, depth));
                continue;
            }

            if (IsWordStart(c, dialect))
            {
                int j = i;
                while (j < n && dialect == DatabaseKind.SqlServer && sql[j] == '@')
                {
                    j++;
                }

                while (j < n && IsWordChar(sql[j], dialect))
                {
                    j++;
                }

                if (j < n && sql[j] == '\'')
                {
                    string upper = sql.Substring(i, j - i).ToUpperInvariant();
                    if (dialect == DatabaseKind.PostgreSql && upper == "E")
                    {
                        // Escape string: a backslash escapes the next character, a quote included.
                        i = ScanEscapeString(sql, j + 1);
                        tokens.Add(Make(TokenKind.Text, sql, start, i, depth));
                        continue;
                    }

                    if (upper == "N")
                    {
                        // National string literal: N'...'
                        i = ScanDelimited(sql, j + 1, '\'', "Unterminated string literal.");
                        tokens.Add(Make(TokenKind.Text, sql, start, i, depth));
                        continue;
                    }

                    if (dialect == DatabaseKind.Oracle && (upper == "Q" || upper == "NQ"))
                    {
                        i = ScanOracleQuote(sql, j);
                        tokens.Add(Make(TokenKind.Text, sql, start, i, depth));
                        continue;
                    }
                }

                if (dialect == DatabaseKind.PostgreSql && j == i + 1 && c is 'U' or 'u'
                    && j + 1 < n && sql[j] == '&' && sql[j + 1] == '"')
                {
                    // U&"s\0065cret": the escapes would have to be decoded to know the name.
                    throw new SqlSyntaxException("Identifiers with Unicode escapes (U&\"...\") are not supported.");
                }

                i = j;
                tokens.Add(Make(TokenKind.Word, sql, start, j, depth));
                continue;
            }

            if (c == ';')
            {
                tokens.Add(Make(TokenKind.Semicolon, sql, i, i + 1, depth));
                i++;
                continue;
            }

            if (c == '(')
            {
                tokens.Add(Make(TokenKind.Punctuation, sql, i, i + 1, depth));
                if (++depth > MaxDepth)
                {
                    throw new SqlSyntaxException("Too many nested parentheses.");
                }

                i++;
                continue;
            }

            if (c == ')')
            {
                if (depth == 0)
                {
                    throw new SqlSyntaxException("Unbalanced parentheses.");
                }

                depth--;
                tokens.Add(Make(TokenKind.Punctuation, sql, i, i + 1, depth));
                i++;
                continue;
            }

            if (dialect != DatabaseKind.PostgreSql && (c < ' ' || c >= '\x7F'))
            {
                throw new SqlSyntaxException("Unexpected character in the SQL.");
            }

            tokens.Add(Make(TokenKind.Punctuation, sql, i, i + 1, depth));
            i++;
        }
    }

    /// <summary>
    /// Returns the index just after the ')' that closes the '(' at <paramref name="open"/>, or -1 when it
    /// is not closed before <paramref name="end"/>.
    /// </summary>
    public static int SkipGroup(IReadOnlyList<Token> tokens, int open, int end)
    {
        int depth = tokens[open].Depth;
        for (int k = open + 1; k < end; k++)
        {
            if (tokens[k].IsPunctuation(')') && tokens[k].Depth == depth)
            {
                return k + 1;
            }
        }

        return -1;
    }

    /// <summary>Scans a delimited literal or identifier whose body starts at <paramref name="from"/>; doubled closers are escapes.</summary>
    private static int ScanDelimited(string sql, int from, char close, string message)
    {
        int i = from;
        while (true)
        {
            int k = sql.IndexOf(close, i);
            if (k < 0)
            {
                throw new SqlSyntaxException(message);
            }

            if (k + 1 < sql.Length && sql[k + 1] == close)
            {
                i = k + 2;
                continue;
            }

            return k + 1;
        }
    }

    /// <summary>Scans an Oracle alternative quote q'X...X' whose opening quote is at <paramref name="quote"/>.</summary>
    private static int ScanOracleQuote(string sql, int quote)
    {
        int delimiter = quote + 1;
        if (delimiter >= sql.Length || char.IsWhiteSpace(sql[delimiter]))
        {
            throw new SqlSyntaxException("Invalid Oracle quote delimiter.");
        }

        char open = sql[delimiter];
        char close = open switch
        {
            '[' => ']',
            '{' => '}',
            '(' => ')',
            '<' => '>',
            _ => open,
        };

        int found = sql.IndexOf(new string([close, '\'']), delimiter + 1, StringComparison.Ordinal);
        if (found < 0)
        {
            throw new SqlSyntaxException("Unterminated Oracle quoted literal.");
        }

        return found + 2;
    }

    /// <summary>
    /// Characters that separate tokens. PostgreSQL: only ASCII blanks (any character above 0x7F, a non-breaking space
    /// included, is part of an identifier there). SQL Server: also control characters and the zero-width space.
    /// </summary>
    private static bool IsBlank(char c, DatabaseKind dialect) => dialect switch
    {
        DatabaseKind.PostgreSql => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v',
        DatabaseKind.SqlServer => char.IsWhiteSpace(c) || c is (> '\0' and < ' ') or '\u200B',
        _ => char.IsWhiteSpace(c),
    };

    /// <summary>
    /// Scans a number the way the server does, because it may end right where a word starts: SQL Server reads "0x1JOIN"
    /// as 0x1 JOIN and "1eFROM" as 1e FROM. Oracle and PostgreSQL are not as clear (it changes with the version), so a
    /// word glued to a number there is accepted only when its first letter cannot belong to the number.
    /// </summary>
    private static int ScanNumber(string sql, int start, DatabaseKind dialect)
    {
        int n = sql.Length;
        bool postgres = dialect == DatabaseKind.PostgreSql;
        bool certain = true;
        int i = start;
        if (sql[i] == '0' && i + 1 < n && dialect != DatabaseKind.Oracle
            && (sql[i + 1] is 'x' or 'X' || (postgres && sql[i + 1] is 'o' or 'O' or 'b' or 'B')))
        {
            i += 2;
            while (i < n && (char.IsAsciiHexDigit(sql[i]) || (postgres && sql[i] == '_')))
            {
                i++;
            }

            certain = false;
        }
        else
        {
            i = SkipDigits(sql, i, postgres);
            if (i < n && sql[i] == '.' && !(i + 1 < n && sql[i + 1] == '.'))
            {
                i = SkipDigits(sql, i + 1, postgres); // not the ".." of a PL/SQL range
            }

            if (i < n && sql[i] is 'e' or 'E')
            {
                i++;
                if (i + 1 < n && sql[i] is '+' or '-' && char.IsAsciiDigit(sql[i + 1]))
                {
                    i++;
                }

                i = SkipDigits(sql, i, postgres);
                certain = false;
            }

            if (dialect == DatabaseKind.Oracle && i < n && sql[i] is 'f' or 'F' or 'd' or 'D')
            {
                i++;
                certain = false;
            }
        }

        if (dialect != DatabaseKind.SqlServer && i < n && IsWordChar(sql[i], dialect) && (!certain || sql[i] == '_'))
        {
            throw new SqlSyntaxException("Separate the number from the word after it.");
        }

        return i;
    }

    private static int SkipDigits(string sql, int i, bool underscores)
    {
        while (i < sql.Length && (char.IsAsciiDigit(sql[i])
            || (underscores && sql[i] == '_' && i + 1 < sql.Length && char.IsAsciiDigit(sql[i + 1]))))
        {
            i++;
        }

        return i;
    }

    /// <summary>
    /// Skips a PostgreSQL or SQL Server block comment that starts at <paramref name="start"/>. They nest, so
    /// "/* /* */ */" is one comment. Returns the index just after it.
    /// </summary>
    private static int SkipNestedComment(string sql, int start)
    {
        int level = 0;
        int i = start;
        while (i < sql.Length)
        {
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                level++;
                i += 2;
            }
            else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
            {
                level--;
                i += 2;
                if (level == 0)
                {
                    return i;
                }
            }
            else
            {
                i++;
            }
        }

        throw new SqlSyntaxException("Unterminated block comment.");
    }

    /// <summary>
    /// Scans the body of a PostgreSQL E'...' string, where a backslash escapes the next character. A segment that
    /// continues it on a later line ('...' after a line break) is still an escape string for the server, so it is
    /// scanned the same way and belongs to the same token.
    /// </summary>
    private static int ScanEscapeString(string sql, int from)
    {
        int i = from;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '\\')
            {
                i += 2;
                continue;
            }

            if (c == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }

                int next = ContinuationQuote(sql, i + 1);
                if (next < 0)
                {
                    return i + 1;
                }

                i = next + 1;
                continue;
            }

            i++;
        }

        throw new SqlSyntaxException("Unterminated string literal.");
    }

    /// <summary>
    /// PostgreSQL string continuation: after a closing quote, blanks and "--" comments, at least one line break,
    /// then more blanks, line breaks and "--" comments, then a quote. Returns the index of that quote, or -1.
    /// </summary>
    internal static int ContinuationQuote(string sql, int from)
    {
        int i = from;
        bool newline = false;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\n' or '\r')
            {
                newline = true;
                i++;
            }
            else if (c is ' ' or '\t' or '\f' or '\v')
            {
                i++;
            }
            else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] is not ('\n' or '\r'))
                {
                    i++;
                }
            }
            else
            {
                return newline && c == '\'' ? i : -1;
            }
        }

        return -1;
    }

    /// <summary>
    /// Scans what starts with '$' in PostgreSQL: a positional parameter ($1) or a dollar-quoted string ($$...$$
    /// or $tag$...$tag$, closed by the same tag). Anything else is refused.
    /// </summary>
    private static int ScanDollar(string sql, int start, out TokenKind kind)
    {
        int n = sql.Length;
        int i = start + 1;
        if (i < n && char.IsAsciiDigit(sql[i]))
        {
            while (i < n && char.IsAsciiDigit(sql[i]))
            {
                i++;
            }

            kind = TokenKind.Parameter;
            return i;
        }

        if (i < n && sql[i] != '$')
        {
            if (!IsDollarTagStart(sql[i]))
            {
                throw new SqlSyntaxException("Unexpected '$' in the SQL.");
            }

            while (i < n && IsDollarTagChar(sql[i]))
            {
                i++;
            }
        }

        if (i >= n || sql[i] != '$')
        {
            throw new SqlSyntaxException("Unexpected '$' in the SQL.");
        }

        string delimiter = sql.Substring(start, i - start + 1);
        int close = sql.IndexOf(delimiter, i + 1, StringComparison.Ordinal);
        if (close < 0)
        {
            throw new SqlSyntaxException("Unterminated dollar-quoted string.");
        }

        kind = TokenKind.Text;
        return close + delimiter.Length;
    }

    private static bool IsDollarTagStart(char c) => char.IsAsciiLetter(c) || c == '_' || c > '\x7F';

    private static bool IsDollarTagChar(char c) => IsDollarTagStart(c) || char.IsAsciiDigit(c);

    /// <summary>
    /// PostgreSQL identifiers are letters, digits, '_' and '$', and every non-ASCII character counts as a letter;
    /// '#' and '@' are operators there. SQL Server takes '@' inside a name, and combining marks and format characters
    /// that .NET does not call letters: every non-ASCII character that is not a blank counts as a letter.
    /// </summary>
    private static bool IsWordStart(char c, DatabaseKind dialect) => dialect switch
    {
        DatabaseKind.PostgreSql => char.IsLetter(c) || c == '_' || c > '\x7F',
        DatabaseKind.SqlServer => char.IsLetter(c) || c is '_' or '#' or '@' || (c > '\x7F' && !IsBlank(c, dialect)),
        _ => char.IsLetter(c) || c is '_' or '#',
    };

    private static bool IsWordChar(char c, DatabaseKind dialect) =>
        IsWordStart(c, dialect) || char.IsLetterOrDigit(c) || c == '$';

    /// <summary>
    /// <see cref="Token.Upper"/> has only its ASCII letters upper-cased. Keywords are ASCII, so a non-ASCII letter that
    /// upper-cases to an ASCII one (U+017F upper-cases to 'S') must not turn an identifier into a keyword.
    /// </summary>
    private static Token Make(TokenKind kind, string sql, int start, int end, int depth)
    {
        string value = sql.Substring(start, end - start);
        return new Token(kind, value, kind == TokenKind.Word ? AsciiUpper(value) : value, start, end, depth);
    }

    internal static string AsciiUpper(string value) =>
        string.Create(value.Length, value, static (span, source) =>
        {
            for (int k = 0; k < source.Length; k++)
            {
                span[k] = char.IsAsciiLetterLower(source[k]) ? (char)(source[k] - 32) : source[k];
            }
        });
}

namespace Doorman.SqlAnalysis;

/// <summary>
/// Tokenizer for MySQL and MariaDB, following the server's lexer under the sql_mode the provider pins (backslash escapes
/// on, "..." is a string): '#' comments, "-- " comments only when a blank follows, backtick identifiers, identifiers that
/// start with a digit. What the server could read in another way is refused: executable comments, optimizer hints
/// (SET_VAR changes the session), ODBC braces, '?' placeholders, ':=', '\' outside strings and names that start with '$'
/// (dollar quoting in recent versions).
/// </summary>
internal static class MySqlTokenizer
{
    /// <summary>Splits the SQL into tokens. Throws <see cref="SqlSyntaxException"/> for text it does not read with certainty.</summary>
    public static List<Token> Tokenize(string sql)
    {
        if (sql.Contains('\0'))
        {
            throw new SqlSyntaxException("Unexpected control character in the SQL.");
        }

        var tokens = new List<Token>();
        int depth = 0;
        int i = 0;
        Scan(sql, tokens, ref i, ref depth);
        if (depth != 0)
        {
            throw new SqlSyntaxException("Unbalanced parentheses.");
        }

        return tokens;
    }

    /// <summary>
    /// Adds the tokens from <paramref name="i"/> on. When it throws, <paramref name="i"/> is the start of what could not be
    /// read and <paramref name="tokens"/> holds everything before it, as in <see cref="SqlTokenizer.Scan"/>.
    /// </summary>
    internal static void Scan(string sql, List<Token> tokens, ref int i, ref int depth)
    {
        int n = sql.Length;

        while (i < n)
        {
            char c = sql[i];
            char next = i + 1 < n ? sql[i + 1] : '\0';
            if (IsBlank(c))
            {
                i++;
                continue;
            }

            if (c < ' ' || c == '\x7F')
            {
                throw new SqlSyntaxException("Unexpected control character in the SQL.");
            }

            if (c == '#' || (c == '-' && next == '-' && StartsDashComment(sql, i)))
            {
                int eol = sql.IndexOf('\n', i);
                i = eol < 0 ? n : eol + 1;
                continue;
            }

            if (c == '/' && next == '*')
            {
                i = SkipComment(sql, i);
                continue;
            }

            int start = i;
            switch (c)
            {
                case '\'' or '"':
                    i = ScanString(sql, i);
                    tokens.Add(Make(TokenKind.Text, sql, start, i, depth));
                    continue;

                case '`':
                    i = ScanBacktick(sql, i);
                    tokens.Add(Make(TokenKind.QuotedIdentifier, sql, start, i, depth));
                    continue;

                case ';' when depth > 0:
                    throw new SqlSyntaxException("Unbalanced parentheses.");

                case ';':
                    tokens.Add(Make(TokenKind.Semicolon, sql, i, ++i, depth));
                    continue;

                case '(' when depth == SqlTokenizer.MaxDepth:
                    throw new SqlSyntaxException("Too many nested parentheses.");

                case '(':
                    tokens.Add(Make(TokenKind.Punctuation, sql, i, ++i, depth++));
                    continue;

                case ')' when depth == 0:
                    throw new SqlSyntaxException("Unbalanced parentheses.");

                case ')':
                    tokens.Add(Make(TokenKind.Punctuation, sql, i, ++i, --depth));
                    continue;

                case '$' or '{' or '}' or '\\':
                    throw new SqlSyntaxException($"Unexpected '{c}' in the SQL.");

                case '?':
                    throw new SqlSyntaxException("'?' placeholders are not supported.");

                case ':' when next == '=':
                    throw new SqlSyntaxException("Assigning user variables (:=) is not supported.");

                case '@' when !(next is '@' or '\'' or '"' or '`' || IsWordChar(next)):
                    throw new SqlSyntaxException("Unexpected '@' in the SQL.");
            }

            // "t.1a": right after an unquoted name and its dot, everything is an identifier, digits included.
            bool afterNameDot = tokens.Count >= 2 && tokens[^1].IsPunctuation('.') && tokens[^1].End == i
                && tokens[^2].Kind == TokenKind.Word && tokens[^2].End == tokens[^1].Start;
            if (c == '.' && char.IsAsciiDigit(next))
            {
                bool touching = tokens.Count > 0 && tokens[^1].End == i;
                if (touching && tokens[^1].Kind == TokenKind.QuotedIdentifier)
                {
                    throw new SqlSyntaxException("A name that starts with a digit after '.' must be quoted.");
                }

                if (!(touching && tokens[^1].Kind == TokenKind.Word))
                {
                    i = ScanFraction(sql, i);
                    tokens.Add(Make(TokenKind.Number, sql, start, i, depth));
                    continue;
                }
            }

            if (!IsWordChar(c))
            {
                tokens.Add(Make(TokenKind.Punctuation, sql, i, ++i, depth));
                continue;
            }

            var kind = TokenKind.Word;
            int end;
            if (char.IsAsciiDigit(c) && !afterNameDot)
            {
                end = ScanNumberOrName(sql, i, out kind);
            }
            else
            {
                end = WordEnd(sql, i);
                if (end - start == 1 && c is 'N' or 'n' or 'X' or 'x' or 'B' or 'b' && end < n && sql[end] == '\'')
                {
                    end = ScanString(sql, end); // N'...', X'...', B'...'
                    kind = TokenKind.Text;
                }
            }

            if (kind == TokenKind.Word)
            {
                CheckName(sql, start, end);
            }

            tokens.Add(Make(kind, sql, start, end, depth));
            i = end;
        }
    }

    private static bool IsBlank(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v';

    /// <summary>Letters, digits, '_', '$' and everything above 0x7F (a non-breaking space included).</summary>
    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' || c > '\x7F';

    private static int WordEnd(string sql, int i)
    {
        while (i < sql.Length && IsWordChar(sql[i]))
        {
            i++;
        }

        return i;
    }

    /// <summary>"--" is a comment only before a blank, a control character or the end; "5--3" is two minus signs.</summary>
    private static bool StartsDashComment(string sql, int i)
    {
        if (i + 2 >= sql.Length)
        {
            return true;
        }

        char after = sql[i + 2];
        if (after > '\x7F')
        {
            throw new SqlSyntaxException("Write a space after '--' to start a comment.");
        }

        return after <= ' ' || after == '\x7F';
    }

    private static int SkipComment(string sql, int i)
    {
        char mark = i + 2 < sql.Length ? sql[i + 2] : '\0';
        if (mark == '!' || (mark is 'M' or 'm' && i + 3 < sql.Length && sql[i + 3] == '!'))
        {
            throw new SqlSyntaxException("Executable comments (/*! ... */) are not supported.");
        }

        if (mark == '+')
        {
            throw new SqlSyntaxException("Optimizer hints (/*+ ... */) are not supported.");
        }

        int close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
        return close >= 0 ? close + 2 : throw new SqlSyntaxException("Unterminated block comment.");
    }

    /// <summary>A '...' or "..." string: a backslash escapes the next character and a doubled quote is one quote.</summary>
    private static int ScanString(string sql, int open)
    {
        char quote = sql[open];
        int i = open + 1;
        while (i < sql.Length)
        {
            if (sql[i] == '\\')
            {
                i += 2;
            }
            else if (sql[i] != quote)
            {
                i++;
            }
            else if (i + 1 < sql.Length && sql[i + 1] == quote)
            {
                i += 2;
            }
            else
            {
                return i + 1;
            }
        }

        throw new SqlSyntaxException("Unterminated string literal.");
    }

    /// <summary>A `...` identifier: only a doubled backtick is an escape.</summary>
    private static int ScanBacktick(string sql, int open)
    {
        int i = open + 1;
        while (i < sql.Length)
        {
            if (sql[i] != '`')
            {
                i++;
            }
            else if (i + 1 < sql.Length && sql[i + 1] == '`')
            {
                i += 2;
            }
            else if (i == open + 1)
            {
                break;
            }
            else
            {
                CheckName(sql, open + 1, i);
                return i + 1;
            }
        }

        throw new SqlSyntaxException("Invalid or unterminated quoted identifier.");
    }

    /// <summary>
    /// What starts with a digit: a number (12, 1.5, 1e3, 0x1F, 0b01) or, when letters follow, an identifier
    /// (2024_sales). "1e5x" could be read both ways and is refused.
    /// </summary>
    private static int ScanNumberOrName(string sql, int start, out TokenKind kind)
    {
        int end = WordEnd(sql, start);
        int digits = start;
        while (digits < end && char.IsAsciiDigit(sql[digits]))
        {
            digits++;
        }

        kind = TokenKind.Number;
        if (digits == end)
        {
            return end < sql.Length && sql[end] == '.' ? ScanFraction(sql, end) : end;
        }

        var word = sql.AsSpan(start, end - start);
        if (word.Length > 2 && word[0] == '0'
            && ((word[1] == 'x' && word[2..].IndexOfAnyExcept("0123456789abcdefABCDEF") < 0)
                || (word[1] == 'b' && word[2..].IndexOfAnyExcept("01") < 0)))
        {
            return end;
        }

        if (sql[digits] is 'e' or 'E')
        {
            int exponent = digits + 1;
            if (exponent == end && end + 1 < sql.Length && sql[end] is '+' or '-' && char.IsAsciiDigit(sql[end + 1]))
            {
                return ScanExponent(sql, digits);
            }

            if (exponent < end && char.IsAsciiDigit(sql[exponent]))
            {
                return ScanExponent(sql, digits) == end
                    ? end
                    : throw new SqlSyntaxException("A name that looks like a number must be quoted.");
            }
        }

        kind = TokenKind.Word;
        return end;
    }

    /// <summary>".digits[e[+-]digits]" starting at the dot; "1.FROM t" is the number "1." followed by FROM.</summary>
    private static int ScanFraction(string sql, int dot)
    {
        int i = dot + 1;
        while (i < sql.Length && char.IsAsciiDigit(sql[i]))
        {
            i++;
        }

        return i < sql.Length && sql[i] is 'e' or 'E' ? ScanExponent(sql, i) : i;
    }

    private static int ScanExponent(string sql, int e)
    {
        int i = e + 1;
        if (i < sql.Length && sql[i] is '+' or '-')
        {
            i++;
        }

        int digits = i;
        while (i < sql.Length && char.IsAsciiDigit(sql[i]))
        {
            i++;
        }

        return i > digits ? i : throw new SqlSyntaxException("Invalid number in the SQL.");
    }

    /// <summary>
    /// Refuses the few letters (Kelvin sign, dotted capital I...) that the server may fold to an ordinary letter when table
    /// names ignore case, while the connection's rules compare them as different.
    /// </summary>
    private static void CheckName(string sql, int start, int end)
    {
        for (int k = start; k < end; k++)
        {
            char c = sql[k];
            if (c <= '\x7F')
            {
                continue;
            }

            char lower = char.ToLowerInvariant(c);
            if (c == '\u0130' || (lower != c && char.ToUpperInvariant(lower) != c))
            {
                throw new SqlSyntaxException("Unsupported character in a name.");
            }
        }
    }

    /// <summary>Upper-cases ASCII letters only: keywords are ASCII.</summary>
    private static Token Make(TokenKind kind, string sql, int start, int end, int depth)
    {
        string value = sql[start..end];
        return new Token(kind, value, kind == TokenKind.Word ? SqlTokenizer.AsciiUpper(value) : value, start, end, depth);
    }
}

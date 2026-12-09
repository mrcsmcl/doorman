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

/// <summary>Hand-written tokenizer for Oracle and SQL Server. Comments and whitespace are skipped.</summary>
internal static class SqlTokenizer
{
    /// <summary>Splits the SQL into tokens. Throws <see cref="SqlSyntaxException"/> for unterminated text.</summary>
    public static List<Token> Tokenize(string sql, DatabaseKind dialect)
    {
        var tokens = new List<Token>();
        int depth = 0;
        int i = 0;
        int n = sql.Length;

        while (i < n)
        {
            char c = sql[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                int eol = sql.IndexOf('\n', i);
                i = eol < 0 ? n : eol + 1;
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

            if (char.IsAsciiDigit(c))
            {
                while (i < n && (char.IsAsciiDigit(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }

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

                while (j < n && IsWordChar(sql[j]))
                {
                    j++;
                }

                if (j < n && sql[j] == '\'')
                {
                    string upper = sql.Substring(i, j - i).ToUpperInvariant();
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
                depth++;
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

            tokens.Add(Make(TokenKind.Punctuation, sql, i, i + 1, depth));
            i++;
        }

        if (depth != 0)
        {
            throw new SqlSyntaxException("Unbalanced parentheses.");
        }

        return tokens;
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

    private static bool IsWordStart(char c, DatabaseKind dialect) =>
        char.IsLetter(c) || c == '_' || c == '#' || (dialect == DatabaseKind.SqlServer && c == '@');

    private static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '#' || c == '$';

    private static Token Make(TokenKind kind, string sql, int start, int end, int depth)
    {
        string value = sql.Substring(start, end - start);
        string upper = kind == TokenKind.Word ? value.ToUpperInvariant() : value;
        return new Token(kind, value, upper, start, end, depth);
    }
}

using Doorman.Core;

namespace Doorman.Providers;

/// <summary>Kinds of tokens read by <see cref="SampleSqlTokenizer"/>.</summary>
internal enum SampleTokenKind
{
    Word,
    Text,
    QuotedName,
    Number,
    Punctuation,
}

/// <summary>
/// One token of a write statement: its span in the text and its parenthesis depth. A '(' and its matching ')'
/// share the outer depth; everything between them is one level deeper.
/// </summary>
internal readonly record struct SampleToken(SampleTokenKind Kind, int Start, int End, int Depth, string Upper)
{
    public bool IsWord(string upper) => Kind == SampleTokenKind.Word && Upper == upper;

    public bool IsPunctuation(char c) => Kind == SampleTokenKind.Punctuation && Upper[0] == c;

    /// <summary>A plain word or a quoted name ("..." or [...]).</summary>
    public bool IsName => Kind is SampleTokenKind.Word or SampleTokenKind.QuotedName;
}

/// <summary>
/// Small tokenizer for the write-preview sample: just enough to find the clauses of one UPDATE or DELETE.
/// Comments and whitespace are skipped. Anything it is not sure about (unterminated text or comment, nested
/// block comments, unbalanced parentheses, a PostgreSQL dollar-quoted string) makes it give up, and the caller then
/// keeps the count only.
/// </summary>
internal static class SampleSqlTokenizer
{
    /// <summary>The tokens of <paramref name="sql"/>, or null when the text cannot be read safely.</summary>
    public static List<SampleToken>? Tokenize(string sql, DatabaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(sql);

        var tokens = new List<SampleToken>();
        var sqlServer = kind == DatabaseKind.SqlServer;
        var oracle = kind == DatabaseKind.Oracle;
        var postgres = kind == DatabaseKind.PostgreSql;
        var depth = 0;
        var n = sql.Length;
        var i = 0;

        while (i < n)
        {
            var c = sql[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                var end = sql.IndexOf('\n', i);
                i = end < 0 ? n : end + 1;
                continue;
            }

            if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);

                // T-SQL and PostgreSQL nest block comments; reading them as flat could misplace a clause.
                if (end < 0 || (!oracle && sql.IndexOf("/*", i + 2, end - i - 2, StringComparison.Ordinal) >= 0))
                {
                    return null;
                }

                i = end + 2;
                continue;
            }

            var start = i;

            if (c == '\'')
            {
                i = SkipQuoted(sql, i, '\'');
                if (i < 0)
                {
                    return null;
                }

                tokens.Add(new SampleToken(SampleTokenKind.Text, start, i, depth, string.Empty));
                continue;
            }

            if (c == '"' || (c == '[' && sqlServer))
            {
                i = SkipQuoted(sql, i, c == '"' ? '"' : ']');
                if (i < 0)
                {
                    return null;
                }

                tokens.Add(new SampleToken(SampleTokenKind.QuotedName, start, i, depth, string.Empty));
                continue;
            }

            // PostgreSQL: $1 is a positional parameter; any other '$' starts a dollar-quoted string ($$...$$ or
            // $tag$...$tag$), which is not read here.
            if (postgres && c == '$')
            {
                i++;
                if (i >= n || !char.IsAsciiDigit(sql[i]))
                {
                    return null;
                }

                while (i < n && char.IsAsciiDigit(sql[i]))
                {
                    i++;
                }

                tokens.Add(new SampleToken(SampleTokenKind.Number, start, i, depth, string.Empty));
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                while (i < n && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }

                tokens.Add(new SampleToken(SampleTokenKind.Number, start, i, depth, string.Empty));
                continue;
            }

            if (IsWordStart(c, sqlServer))
            {
                while (i < n && IsWordChar(sql[i], sqlServer, postgres))
                {
                    i++;
                }

                var upper = sql[start..i].ToUpperInvariant();

                // Oracle alternative quoting: q'[...]', nq'{...}' and so on.
                if (oracle && upper is "Q" or "NQ" && i + 1 < n && sql[i] == '\'')
                {
                    i = SkipAlternativeQuote(sql, i);
                    if (i < 0)
                    {
                        return null;
                    }

                    tokens.Add(new SampleToken(SampleTokenKind.Text, start, i, depth, string.Empty));
                    continue;
                }

                // PostgreSQL escape string: E'...', where a backslash escapes the next character.
                if (postgres && upper == "E" && i < n && sql[i] == '\'')
                {
                    i = SkipEscapeString(sql, i);
                    if (i < 0)
                    {
                        return null;
                    }

                    tokens.Add(new SampleToken(SampleTokenKind.Text, start, i, depth, string.Empty));
                    continue;
                }

                tokens.Add(new SampleToken(SampleTokenKind.Word, start, i, depth, upper));
                continue;
            }

            if (c == ')')
            {
                depth--;
                if (depth < 0)
                {
                    return null;
                }
            }

            tokens.Add(new SampleToken(SampleTokenKind.Punctuation, start, i + 1, depth, c.ToString()));
            if (c == '(')
            {
                depth++;
            }

            i++;
        }

        return depth == 0 ? tokens : null;
    }

    /// <summary>Index just after the ')' that closes the '(' at <paramref name="open"/>, or -1 when there is none.</summary>
    public static int IndexAfterClose(IReadOnlyList<SampleToken> tokens, int open)
    {
        var depth = tokens[open].Depth;
        for (var k = open + 1; k < tokens.Count; k++)
        {
            if (tokens[k].Depth == depth && tokens[k].IsPunctuation(')'))
            {
                return k + 1;
            }
        }

        return -1;
    }

    /// <summary>
    /// Reads a dotted name of at most <paramref name="maxParts"/> parts (words or quoted names) starting at
    /// <paramref name="index"/>, which ends just after it. False when there is no such name there.
    /// </summary>
    public static bool ReadName(IReadOnlyList<SampleToken> tokens, ref int index, int maxParts)
    {
        var parts = 0;
        var k = index;
        while (true)
        {
            if (k >= tokens.Count || !tokens[k].IsName)
            {
                return false;
            }

            parts++;
            k++;
            if (k < tokens.Count && tokens[k].IsPunctuation('.'))
            {
                k++;
                continue;
            }

            break;
        }

        if (parts > maxParts)
        {
            return false;
        }

        index = k;
        return true;
    }

    private static bool IsWordStart(char c, bool sqlServer) =>
        char.IsLetter(c) || c == '_' || (sqlServer && (c == '@' || c == '#'));

    /// <summary>'#' is part of a name in T-SQL and Oracle, but an operator in PostgreSQL.</summary>
    private static bool IsWordChar(char c, bool sqlServer, bool postgres) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '$' || (c == '#' && !postgres) || (sqlServer && c == '@');

    /// <summary>
    /// Skips a PostgreSQL E'...' string from its opening quote: a backslash escapes the next character and a doubled
    /// quote is one quote. Returns the index after it, or -1.
    /// </summary>
    private static int SkipEscapeString(string sql, int quote)
    {
        var i = quote + 1;
        while (i < sql.Length)
        {
            if (sql[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (sql[i] == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return -1;
    }

    /// <summary>Skips a run whose closing character is doubled to escape it. Returns the index after it, or -1.</summary>
    private static int SkipQuoted(string sql, int index, char close)
    {
        var i = index + 1;
        while (i < sql.Length)
        {
            if (sql[i] == close)
            {
                if (i + 1 < sql.Length && sql[i + 1] == close)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return -1;
    }

    /// <summary>Skips an alternative quote (q'[...]') from its first quote mark. Returns the index after it, or -1.</summary>
    private static int SkipAlternativeQuote(string sql, int quote)
    {
        if (quote + 1 >= sql.Length || char.IsWhiteSpace(sql[quote + 1]))
        {
            return -1;
        }

        var open = sql[quote + 1];
        var close = open switch { '[' => ']', '{' => '}', '(' => ')', '<' => '>', _ => open };
        var end = sql.IndexOf(close + "'", quote + 2, StringComparison.Ordinal);
        return end < 0 ? -1 : end + 2;
    }
}

using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// Finds the named parameters a statement refers to (<c>:name</c> on Oracle, <c>@name</c> on SQL Server),
/// skipping string literals, quoted identifiers and comments. Used to bind only the parameters a statement
/// uses (Oracle refuses a bound parameter the statement does not have) and to check a saved query.
/// </summary>
public static class SqlParameterScanner
{
    /// <summary>Distinct names, without the prefix, in order of first use. Names compare case-insensitively.</summary>
    public static IReadOnlyList<string> FindReferenced(string sql, DatabaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(sql);

        var prefix = kind == DatabaseKind.SqlServer ? '@' : ':';
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var n = sql.Length;
        var i = 0;

        while (i < n)
        {
            var c = sql[i];

            if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                i = SkipLine(sql, i);
            }
            else if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? n : end + 2;
            }
            else if (c == '\'')
            {
                i = SkipQuoted(sql, i, '\'');
            }
            else if (c == '"')
            {
                i = SkipQuoted(sql, i, '"');
            }
            else if (c == '[' && kind == DatabaseKind.SqlServer)
            {
                i = SkipQuoted(sql, i, ']');
            }
            else if ((c == 'q' || c == 'Q') && kind != DatabaseKind.SqlServer && IsAlternativeQuote(sql, i))
            {
                i = SkipAlternativeQuote(sql, i);
            }
            else if (c == prefix && IsParameterStart(sql, i, prefix))
            {
                var start = i + 1;
                var end = start;
                while (end < n && IsNameChar(sql[end]))
                {
                    end++;
                }

                var name = sql[start..end];
                if (seen.Add(name))
                {
                    found.Add(name);
                }

                i = end;
            }
            else if (IsNameChar(c))
            {
                // Skip a whole word so that "q" in the middle of an identifier is not read as a quote operator.
                while (i < n && IsNameChar(sql[i]))
                {
                    i++;
                }
            }
            else
            {
                i++;
            }
        }

        return found;
    }

    private static bool IsParameterStart(string sql, int index, char prefix)
    {
        // '@@ROWCOUNT' and ':=' are not parameters; the previous character must not continue a word or a prefix run.
        if (index + 1 >= sql.Length || !(char.IsLetter(sql[index + 1]) || sql[index + 1] == '_'))
        {
            return false;
        }

        return index == 0 || !(IsNameChar(sql[index - 1]) || sql[index - 1] == prefix);
    }

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '#' || c == '$';

    private static int SkipLine(string sql, int index)
    {
        var end = sql.IndexOf('\n', index);
        return end < 0 ? sql.Length : end + 1;
    }

    /// <summary>Skips a quoted run whose closing character is doubled to escape it. Returns the index after it.</summary>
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

        return sql.Length;
    }

    /// <summary>Oracle alternative quoting: q'[...]', q'{...}', q'(...)', q'&lt;...&gt;' or any other delimiter character.</summary>
    private static bool IsAlternativeQuote(string sql, int index) =>
        index + 2 < sql.Length
        && sql[index + 1] == '\''
        && !char.IsWhiteSpace(sql[index + 2])
        && (index == 0 || !IsNameChar(sql[index - 1]));

    private static int SkipAlternativeQuote(string sql, int index)
    {
        var open = sql[index + 2];
        var close = open switch { '[' => ']', '{' => '}', '(' => ')', '<' => '>', _ => open };
        var end = sql.IndexOf(close + "'", index + 3, StringComparison.Ordinal);
        return end < 0 ? sql.Length : end + 2;
    }
}

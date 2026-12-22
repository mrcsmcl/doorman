using System.Text.RegularExpressions;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// Finds the named parameters a statement refers to (<c>:name</c> on Oracle, <c>@name</c> on SQL Server,
/// PostgreSQL and MySQL), skipping string literals, quoted identifiers and comments. Used to bind only the parameters a
/// statement uses (Oracle refuses a bound parameter the statement does not have) and to check a saved query.
/// </summary>
public static partial class SqlParameterScanner
{
    /// <summary>
    /// The parameters the Console asks values for: <see cref="FindReferenced"/> without what the SQL defines itself, namely
    /// SQL Server variables of a DECLARE (<c>DECLARE @a INT, @b INT</c>) and the Oracle trigger records (<c>:NEW</c>,
    /// <c>:OLD</c>, <c>:PARENT</c>) when the text creates a trigger. Best effort, on the raw text.
    /// </summary>
    public static IReadOnlyList<string> FindPrompted(string sql, DatabaseKind kind)
    {
        var names = FindReferenced(sql, kind);
        if (names.Count == 0)
        {
            return names;
        }

        var defined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (kind == DatabaseKind.SqlServer)
        {
            foreach (Match declaration in SqlServerDeclaration().Matches(sql))
            {
                foreach (Match variable in DeclaredVariable().Matches(declaration.Groups["body"].Value))
                {
                    defined.Add(variable.Groups[1].Value);
                }
            }
        }
        else if (kind == DatabaseKind.Oracle && OracleTrigger().IsMatch(sql))
        {
            defined.UnionWith(["NEW", "OLD", "PARENT"]);
        }

        return defined.Count == 0 ? names : names.Where(name => !defined.Contains(name)).ToArray();
    }

    /// <summary>True for a name the providers can bind: ASCII letters, digits and '_', not starting with a digit, up to 128.</summary>
    public static bool IsBindableName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length is > 0 and <= 128
            && (char.IsAsciiLetter(name[0]) || name[0] == '_')
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    /// <summary>A DECLARE and its list, up to ';' or a line break that does not follow a comma.</summary>
    [GeneratedRegex(@"\bDECLARE\b(?<body>(?:,[ \t]*\r?\n|[^;\r\n])*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SqlServerDeclaration();

    /// <summary>A variable at the start of a DECLARE list or after one of its commas.</summary>
    [GeneratedRegex(@"(?:^|,)\s*@([A-Za-z_][A-Za-z0-9_#$@]*)", RegexOptions.CultureInvariant)]
    private static partial Regex DeclaredVariable();

    [GeneratedRegex(@"\bCREATE\b[\s\S]*?\bTRIGGER\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OracleTrigger();

    /// <summary>Distinct names, without the prefix, in order of first use. Names compare case-insensitively.</summary>
    public static IReadOnlyList<string> FindReferenced(string sql, DatabaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(sql);

        if (kind == DatabaseKind.PostgreSql)
        {
            var names = new List<string>();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var occurrence in FindPostgreSqlOccurrences(sql))
            {
                if (unique.Add(occurrence.Name))
                {
                    names.Add(occurrence.Name);
                }
            }

            return names;
        }

        if (kind == DatabaseKind.MySql)
        {
            return MySqlStatements.ParameterNames(sql).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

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
                i = SkipLine(sql, i, kind);
            }
            else if (c == '/' && i + 1 < n && sql[i + 1] == '*' && kind == DatabaseKind.SqlServer)
            {
                i = SkipNestedComment(sql, i);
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

    /// <summary>
    /// Every <c>@name</c> of a PostgreSQL statement, with its position, read with the server's lexical rules:
    /// nested block comments, line comments that end at CR or LF, E'' strings with backslash escapes (and their
    /// continuation on a later line), dollar-quoted strings and quoted identifiers. Text the server would refuse
    /// (an unterminated literal) ends the scan.
    /// </summary>
    internal static List<(int Start, int End, string Name)> FindPostgreSqlOccurrences(string sql)
    {
        var found = new List<(int Start, int End, string Name)>();
        var n = sql.Length;
        var i = 0;

        while (i < n)
        {
            var c = sql[i];

            if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                while (i < n && sql[i] is not ('\n' or '\r'))
                {
                    i++;
                }
            }
            else if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                i = SkipNestedComment(sql, i);
            }
            else if (c == '\'')
            {
                i = SkipQuoted(sql, i, '\'');
            }
            else if (c == '"')
            {
                i = SkipQuoted(sql, i, '"');
            }
            else if (c == '$')
            {
                i = SkipDollar(sql, i);
            }
            else if (c == '@' && IsPostgreSqlParameterStart(sql, i))
            {
                var start = i + 1;
                var end = start;
                while (end < n && IsPostgreSqlNameChar(sql[end]))
                {
                    end++;
                }

                found.Add((i, end, sql[start..end]));
                i = end;
            }
            else if (IsPostgreSqlNameChar(c))
            {
                var start = i;
                while (i < n && IsPostgreSqlNameChar(sql[i]))
                {
                    i++;
                }

                if (i - start == 1 && sql[start] is 'E' or 'e' && i < n && sql[i] == '\'')
                {
                    i = SkipEscapeString(sql, i + 1);
                }
            }
            else
            {
                i++;
            }
        }

        return found;
    }

    private static bool IsPostgreSqlParameterStart(string sql, int index) =>
        index + 1 < sql.Length
        && (char.IsAsciiLetter(sql[index + 1]) || sql[index + 1] == '_')
        && (index == 0 || !(IsPostgreSqlNameChar(sql[index - 1]) || sql[index - 1] == '@'));

    private static bool IsPostgreSqlNameChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$' || c > '\x7F';

    private static int SkipNestedComment(string sql, int index)
    {
        var level = 0;
        var i = index;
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

        return sql.Length;
    }

    /// <summary>Body of an E'...' string (backslash escapes the next character), with its continuations.</summary>
    private static int SkipEscapeString(string sql, int from)
    {
        var i = from;
        while (i < sql.Length)
        {
            if (sql[i] == '\\')
            {
                i += 2;
            }
            else if (sql[i] == '\'')
            {
                if (i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }

                var next = ContinuationQuote(sql, i + 1);
                if (next < 0)
                {
                    return i + 1;
                }

                i = next + 1;
            }
            else
            {
                i++;
            }
        }

        return sql.Length;
    }

    /// <summary>After a closing quote: blanks and "--" comments with a line break, then a quote that continues the string.</summary>
    private static int ContinuationQuote(string sql, int from)
    {
        var i = from;
        var newline = false;
        while (i < sql.Length)
        {
            var c = sql[i];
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

    /// <summary>A $n parameter, or a dollar-quoted string ($$...$$, $tag$...$tag$). Returns the index after it.</summary>
    private static int SkipDollar(string sql, int index)
    {
        var i = index + 1;
        if (i < sql.Length && char.IsAsciiDigit(sql[i]))
        {
            while (i < sql.Length && char.IsAsciiDigit(sql[i]))
            {
                i++;
            }

            return i;
        }

        if (i < sql.Length && sql[i] != '$')
        {
            if (!(char.IsAsciiLetter(sql[i]) || sql[i] == '_' || sql[i] > '\x7F'))
            {
                return index + 1;
            }

            while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] > '\x7F'))
            {
                i++;
            }
        }

        if (i >= sql.Length || sql[i] != '$')
        {
            return index + 1;
        }

        var delimiter = sql.Substring(index, i - index + 1);
        var close = sql.IndexOf(delimiter, i + 1, StringComparison.Ordinal);
        return close < 0 ? sql.Length : close + delimiter.Length;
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

    /// <summary>Skips a line comment; SQL Server ends it at CR as well as at LF.</summary>
    private static int SkipLine(string sql, int index, DatabaseKind kind)
    {
        var end = kind == DatabaseKind.SqlServer ? sql.IndexOfAny(['\n', '\r'], index) : sql.IndexOf('\n', index);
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

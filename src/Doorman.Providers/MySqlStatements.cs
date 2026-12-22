using System.Data.Common;
using System.Text;
using MySqlConnector;

namespace Doorman.Providers;

/// <summary>Raised when Doorman itself refuses to send something to MySQL. A DbException, so it is reported like a server error.</summary>
internal sealed class MySqlRefusalException(string message) : DbException(message);

/// <summary>
/// Sends one analyzed statement per command. MySqlConnector always enables multi-statement text on the wire and, for
/// commands that are not prepared, writes the parameter values into the SQL itself. So everything that reads or changes
/// rows runs as a server-side prepared statement: the server refuses a second statement in it and receives the values
/// apart from the text. DDL (not all of it can be prepared) has no parameters and is sent as text, after checking that no
/// ';' is outside its strings and comments.
/// </summary>
internal static class MySqlStatements
{
    private static readonly HashSet<string> Prepared = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "INSERT", "REPLACE", "UPDATE", "DELETE", "CALL",
    };

    /// <summary>Binds the parameters and prepares the command. The connection must be open.</summary>
    public static void Prepare(MySqlCommand command, string statementText, IReadOnlyDictionary<string, object?> parameters)
    {
        if (!IsPrepared(statementText))
        {
            RequireSingleStatement(statementText);
            return;
        }

        var (text, values) = Rewrite(statementText, parameters);
        command.CommandText = text;
        foreach (var value in values)
        {
            command.Parameters.Add(new MySqlParameter { Value = value ?? DBNull.Value });
        }

        command.Prepare();
    }

    /// <summary>True when the first word is one of the statements that are prepared.</summary>
    internal static bool IsPrepared(string sql)
    {
        foreach (var (start, end, kind) in Scan(sql))
        {
            if (kind == PartKind.Word)
            {
                return Prepared.Contains(sql[start..end]);
            }

            if (kind != PartKind.Comment)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// The text to prepare: each @name becomes a '?' (one value per use), and comments become a blank that keeps their line
    /// breaks, because the driver looks for ';' and '?' with a comment rule slightly different from the server's. Throws for
    /// a ';', an executable comment or a parameter without a value.
    /// </summary>
    internal static (string Text, IReadOnlyList<object?> Values) Rewrite(
        string sql, IReadOnlyDictionary<string, object?> parameters)
    {
        var lookup = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase);
        var text = new StringBuilder(sql.Length);
        var values = new List<object?>();
        var copied = 0;
        foreach (var (start, end, kind) in Scan(sql))
        {
            switch (kind)
            {
                case PartKind.Parameter:
                    var name = sql[(start + 1)..end];
                    if (!lookup.TryGetValue(name, out var value))
                    {
                        throw new MySqlRefusalException($"No value was given for the parameter @{name}.");
                    }

                    text.Append(sql, copied, start - copied).Append('?');
                    values.Add(value);
                    copied = end;
                    break;

                case PartKind.Comment:
                    text.Append(sql, copied, start - copied).Append(' ');
                    text.Append('\n', sql.AsSpan(start, end - start).Count('\n'));
                    copied = end;
                    break;
            }
        }

        text.Append(sql, copied, sql.Length - copied);
        return (text.ToString(), values);
    }

    /// <summary>Throws when the text could hold a second statement or executable comment.</summary>
    internal static void RequireSingleStatement(string sql)
    {
        foreach (var _ in Scan(sql))
        {
        }
    }

    /// <summary>The names of the @name parameters, in order, with the places they are used.</summary>
    public static IEnumerable<string> ParameterNames(string sql)
    {
        List<string> names = [];
        try
        {
            foreach (var (start, end, kind) in Scan(sql, allowSeveral: true))
            {
                if (kind == PartKind.Parameter)
                {
                    names.Add(sql[(start + 1)..end]);
                }
            }
        }
        catch (MySqlRefusalException)
        {
            // Text that would be refused: what was found so far is enough to ask for values.
        }

        return names;
    }

    internal enum PartKind
    {
        Word,
        Parameter,
        Comment,
        Quoted,
    }

    /// <summary>
    /// The words, parameters, comments and quoted runs of a statement, read with the server's rules under the sql_mode the
    /// provider sets (the same rules as the analyzer's tokenizer).
    /// </summary>
    private static IEnumerable<(int Start, int End, PartKind Kind)> Scan(string sql, bool allowSeveral = false)
    {
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
            var start = i;
            if (c == '#' || (c == '-' && next == '-' && (i + 2 >= sql.Length || sql[i + 2] is <= ' ' or '\x7F')))
            {
                var eol = sql.IndexOf('\n', i);
                i = eol < 0 ? sql.Length : eol + 1;
                yield return (start, i, PartKind.Comment);
            }
            else if (c == '/' && next == '*')
            {
                var mark = i + 2 < sql.Length ? sql[i + 2] : '\0';
                var close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0 || mark is '!' or '+' || (mark is 'M' or 'm' && i + 3 < sql.Length && sql[i + 3] == '!'))
                {
                    throw new MySqlRefusalException("Executable or unterminated comments are not sent to the server.");
                }

                i = close + 2;
                yield return (start, i, PartKind.Comment);
            }
            else if (c is '\'' or '"' or '`')
            {
                i = SkipQuoted(sql, i);
                yield return (start, i, PartKind.Quoted);
            }
            else if (c == ';' && !allowSeveral)
            {
                throw new MySqlRefusalException("Only one statement can be sent at a time.");
            }
            else if (c == '@' && next == '@')
            {
                i += 2; // @@system_variable
                while (i < sql.Length && (IsNameChar(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }
            }
            else if (c == '@' && (char.IsAsciiLetter(next) || next == '_') && !(i > 0 && (IsNameChar(sql[i - 1]) || IsQuote(sql[i - 1]))))
            {
                i++;
                while (i < sql.Length && IsNameChar(sql[i]))
                {
                    i++;
                }

                yield return (start, i, PartKind.Parameter);
            }
            else if (IsNameChar(c))
            {
                while (i < sql.Length && IsNameChar(sql[i]))
                {
                    i++;
                }

                yield return (start, i, PartKind.Word);
            }
            else
            {
                i++;
            }
        }
    }

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' || c > '\x7F';

    private static bool IsQuote(char c) => c is '\'' or '"' or '`';

    /// <summary>After the quoted run: a doubled quote is one quote; '\' escapes in strings, not in backticks.</summary>
    private static int SkipQuoted(string sql, int open)
    {
        var quote = sql[open];
        var i = open + 1;
        while (i < sql.Length)
        {
            if (sql[i] == '\\' && quote != '`')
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

        throw new MySqlRefusalException("Unterminated quoted text is not sent to the server.");
    }
}

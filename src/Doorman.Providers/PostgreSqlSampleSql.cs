using System.Globalization;
using System.Text;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// A primary-key column of the sampled table: its name and its type as <c>format_type</c> writes it, with the type
/// modifier (a bare <c>character</c> would mean <c>char(1)</c> and cut the key when cast back).
/// </summary>
internal sealed record PostgreSqlKeyColumn(string Name, string Type);

/// <summary>
/// The reads that sample one PostgreSQL UPDATE or DELETE: the target rows before it runs (with the statement's own
/// condition), and the same rows by primary key after an UPDATE. Table, alias and condition are the statement's text,
/// never rewritten; the statement itself is never changed.
/// </summary>
/// <param name="Target">The table as written, with its schema when one was written.</param>
/// <param name="Alias">The table alias as written (without AS); null when there is none.</param>
/// <param name="Condition">The text after WHERE; null when the statement has no WHERE.</param>
/// <param name="HasAfter">True for UPDATE; a DELETE has no rows after.</param>
/// <param name="SetColumns">
/// UPDATE: the columns the SET list assigns, folded as the server folds them (unquoted names to lower case). Empty
/// for DELETE.
/// </param>
internal sealed record PostgreSqlSamplePlan(
    string Target, string? Alias, string? Condition, bool HasAfter, IReadOnlyList<string> SetColumns)
{
    /// <summary>
    /// What the sampler asks the catalog before anything else, with the target as written bound as $1 (to_regclass
    /// reads it with the statement's own quoting, case folding and search path). One row per primary-key column, in
    /// key order (a single row with null key columns when there is no primary key); no row when the name does not
    /// resolve. Column 0 is true only for a plain table (not a view, foreign or partitioned table) with no
    /// inheritance children and no rules: anything else can make the statement touch rows the sample reads do not see.
    /// </summary>
    public const string TableQuery =
        "SELECT c.relkind = 'r' AND NOT c.relhassubclass AND NOT c.relhasrules, a.attname::text, " +
        "pg_catalog.format_type(a.atttypid, a.atttypmod) " +
        "FROM pg_catalog.pg_class c " +
        "LEFT JOIN pg_catalog.pg_index i ON i.indrelid = c.oid AND i.indisprimary " +
        "LEFT JOIN LATERAL unnest(i.indkey::int2[]) WITH ORDINALITY AS k(attnum, position) ON true " +
        "LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.attnum " +
        "WHERE c.oid = pg_catalog.to_regclass($1) " +
        "ORDER BY k.position";

    /// <summary>What "<c>ref.*</c>" and the key columns are qualified with: the alias, or the table as written.</summary>
    private string Reference => Alias ?? Target;

    private string From => Alias is null ? Target : Target + " AS " + Alias;

    /// <summary>True when the UPDATE assigns one of <paramref name="keys"/> (then its rows cannot be found again by key).</summary>
    public bool AssignsAny(IReadOnlyList<PostgreSqlKeyColumn> keys) =>
        keys.Any(key => SetColumns.Contains(key.Name, StringComparer.Ordinal));

    /// <summary>
    /// The key columns as text (one column each), then every column, of at most <paramref name="rows"/> rows the
    /// statement's condition selects. The condition is wrapped as written; a line break before the closing
    /// parenthesis ends any line comment. Its @name parameters are bound as in the statement.
    /// </summary>
    public string BeforeQuery(int rows, IReadOnlyList<PostgreSqlKeyColumn> keys)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);

        var limit = rows.ToString(CultureInfo.InvariantCulture);
        var where = Condition is null ? string.Empty : $" WHERE ({Condition}\n)";
        return $"SELECT {KeyList(keys)}{Reference}.* FROM {From}{where} LIMIT {limit}";
    }

    /// <summary>
    /// The key columns as text, then every column, of the rows whose keys are bound as text in $1, $2... (key by key,
    /// row by row: <paramref name="count"/> rows of <c>keys.Count</c> values). Each value is cast back to its column's
    /// type, so the primary-key index can be used.
    /// </summary>
    public string AfterQuery(int count, IReadOnlyList<PostgreSqlKeyColumn> keys)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(keys.Count, 1);

        var single = keys.Count == 1;
        var columns = string.Join(", ", keys.Select(key => Reference + "." + PostgreSqlNames.Quote(key.Name)));
        var list = new StringBuilder();
        var position = 1;
        for (var row = 0; row < count; row++)
        {
            if (row > 0)
            {
                list.Append(", ");
            }

            if (!single)
            {
                list.Append('(');
            }

            for (var k = 0; k < keys.Count; k++)
            {
                if (k > 0)
                {
                    list.Append(", ");
                }

                list.Append("CAST($").Append(position.ToString(CultureInfo.InvariantCulture))
                    .Append(" AS ").Append(keys[k].Type).Append(')');
                position++;
            }

            if (!single)
            {
                list.Append(')');
            }
        }

        var left = single ? columns : "(" + columns + ")";
        return $"SELECT {KeyList(keys)}{Reference}.* FROM {From} WHERE {left} IN ({list})";
    }

    private string KeyList(IReadOnlyList<PostgreSqlKeyColumn> keys)
    {
        var text = new StringBuilder();
        foreach (var key in keys)
        {
            text.Append(Reference).Append('.').Append(PostgreSqlNames.Quote(key.Name)).Append("::text, ");
        }

        return text.ToString();
    }
}

/// <summary>
/// Reads one PostgreSQL UPDATE or DELETE of a single table: <c>UPDATE table [[AS] alias] SET ... [WHERE ...]</c> or
/// <c>DELETE FROM table [[AS] alias] [WHERE ...]</c>, the table with its schema or not. WITH (data-modifying CTEs),
/// ONLY and <c>table *</c> (inheritance), UPDATE ... FROM, DELETE ... USING, WHERE CURRENT OF, RETURNING, and
/// anything the tokenizer cannot read (dollar quotes, nested comments) give no plan, and the preview keeps the count
/// only. INSERT, MERGE and upserts are never planned.
/// </summary>
internal static class PostgreSqlSampleSql
{
    /// <summary>The sample plan of the statement, or null when it is not a plain single-table UPDATE or DELETE.</summary>
    public static PostgreSqlSamplePlan? Plan(SqlStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);

        if (statement.Kind is not (StatementKind.Update or StatementKind.Delete))
        {
            return null;
        }

        // A ';' means more than one statement here (the analyzer splits on it): not this planner's case.
        var tokens = SampleSqlTokenizer.Tokenize(statement.Text, DatabaseKind.PostgreSql);
        if (tokens is null || tokens.Count == 0 || tokens.Any(token => token.IsPunctuation(';')))
        {
            return null;
        }

        var update = statement.Kind == StatementKind.Update;
        if (!tokens[0].IsWord(update ? "UPDATE" : "DELETE"))
        {
            return null;
        }

        var i = 1;
        if (!update)
        {
            if (i >= tokens.Count || !tokens[i].IsWord("FROM"))
            {
                return null;
            }

            i++;
        }

        var targetStart = i;
        if (i >= tokens.Count || IsKeyword(tokens[i]) || !SampleSqlTokenizer.ReadName(tokens, ref i, 2))
        {
            return null;
        }

        var targetEnd = i - 1;
        if (i < tokens.Count && tokens[i].Kind == SampleTokenKind.Punctuation)
        {
            // "table *" (inheritance), a third name part, a function call.
            return null;
        }

        int? alias = null;
        if (i < tokens.Count && tokens[i].IsWord("AS"))
        {
            i++;
            if (i >= tokens.Count || !tokens[i].IsName || IsKeyword(tokens[i]))
            {
                return null;
            }
        }

        if (i < tokens.Count && tokens[i].IsName && !IsKeyword(tokens[i]))
        {
            alias = i;
            i++;
        }

        IReadOnlyList<string> setColumns = [];
        if (update)
        {
            if (i >= tokens.Count || !tokens[i].IsWord("SET"))
            {
                return null;
            }

            var assigned = ReadSetColumns(tokens, statement.Text, i + 1);
            if (assigned is null)
            {
                return null;
            }

            setColumns = assigned;
        }
        else if (i < tokens.Count && !tokens[i].IsWord("WHERE"))
        {
            // USING, RETURNING or anything else.
            return null;
        }

        var where = -1;
        for (var k = i; k < tokens.Count; k++)
        {
            var token = tokens[k];
            if (token.Depth != 0)
            {
                continue;
            }

            if (token.IsWord("RETURNING") || token.IsWord("USING") || IsFromClause(tokens, k))
            {
                return null;
            }

            if (where < 0 && token.IsWord("WHERE"))
            {
                where = k;
            }
        }

        if (where == tokens.Count - 1
            || (where >= 0 && tokens[where + 1].IsWord("CURRENT") && where + 2 < tokens.Count && tokens[where + 2].IsWord("OF")))
        {
            return null;
        }

        var text = statement.Text;
        return new PostgreSqlSamplePlan(
            text[tokens[targetStart].Start..tokens[targetEnd].End],
            alias is { } a ? text[tokens[a].Start..tokens[a].End] : null,
            where < 0 ? null : text[tokens[where + 1].Start..tokens[^1].End],
            update,
            setColumns);
    }

    /// <summary>
    /// The columns a SET list assigns, from the token after SET to the top-level WHERE (or the end): each item is
    /// <c>column[.field|[i]] = ...</c> or <c>(column, ...) = ...</c>. Null when an item does not read as one.
    /// </summary>
    private static List<string>? ReadSetColumns(IReadOnlyList<SampleToken> tokens, string text, int start)
    {
        var columns = new List<string>();
        var k = start;
        while (true)
        {
            if (k >= tokens.Count || IsSetEnd(tokens, k))
            {
                return null;
            }

            if (tokens[k].IsPunctuation('('))
            {
                var close = SampleSqlTokenizer.IndexAfterClose(tokens, k) - 1;
                if (close < 0)
                {
                    return null;
                }

                var expectName = true;
                for (var m = k + 1; m < close; m++)
                {
                    var token = tokens[m];
                    if (token.Depth != tokens[k].Depth + 1)
                    {
                        continue;
                    }

                    if (expectName)
                    {
                        if (!token.IsName || !EndsTarget(tokens, m + 1, inList: true))
                        {
                            return null;
                        }

                        columns.Add(Fold(token, text));
                        expectName = false;
                    }
                    else if (token.IsPunctuation(','))
                    {
                        expectName = true;
                    }
                }

                if (expectName)
                {
                    return null;
                }

                k = close + 1;
            }
            else if (tokens[k].IsName && EndsTarget(tokens, k + 1, inList: false))
            {
                columns.Add(Fold(tokens[k], text));
                k++;
            }
            else
            {
                return null;
            }

            // Skip the rest of the item: to the next comma outside parentheses and brackets, or the end of the list.
            var brackets = 0;
            while (k < tokens.Count && !(tokens[k].Depth == 0 && IsSetEnd(tokens, k)))
            {
                var token = tokens[k];
                if (token.Depth == 0)
                {
                    if (token.IsPunctuation('['))
                    {
                        brackets++;
                    }
                    else if (token.IsPunctuation(']'))
                    {
                        brackets--;
                    }
                    else if (brackets == 0 && token.IsPunctuation(','))
                    {
                        break;
                    }
                }

                k++;
            }

            if (k >= tokens.Count || IsSetEnd(tokens, k))
            {
                return brackets == 0 ? columns : null;
            }

            k++;
        }
    }

    /// <summary>
    /// True when the token at <paramref name="index"/> may follow an assigned column: '=' (or, in a column list,
    /// ',' or ')'), or the '.' or '[' of a field or element.
    /// </summary>
    private static bool EndsTarget(IReadOnlyList<SampleToken> tokens, int index, bool inList)
    {
        if (index >= tokens.Count)
        {
            return false;
        }

        var token = tokens[index];
        return token.IsPunctuation('=') || token.IsPunctuation('.') || token.IsPunctuation('[')
            || (inList && (token.IsPunctuation(',') || token.IsPunctuation(')')));
    }

    /// <summary>WHERE, RETURNING or a FROM clause (not the FROM of IS [NOT] DISTINCT FROM).</summary>
    private static bool IsSetEnd(IReadOnlyList<SampleToken> tokens, int index) =>
        tokens[index].IsWord("WHERE") || tokens[index].IsWord("RETURNING") || IsFromClause(tokens, index);

    private static bool IsFromClause(IReadOnlyList<SampleToken> tokens, int index) =>
        tokens[index].IsWord("FROM") && (index == 0 || !tokens[index - 1].IsWord("DISTINCT"));

    /// <summary>The column name as the server reads it: unquoted folded to lower case, quoted with "" undoubled.</summary>
    private static string Fold(SampleToken token, string text)
    {
        var raw = text[token.Start..token.End];
        return token.Kind == SampleTokenKind.QuotedName
            ? raw[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : PostgreSqlNames.Fold(raw);
    }

    /// <summary>Words that may follow the target and are not an alias, plus the ones that start an unsupported target.</summary>
    private static bool IsKeyword(SampleToken token) =>
        token.Kind == SampleTokenKind.Word
        && token.Upper is "SET" or "WHERE" or "RETURNING" or "USING" or "FROM" or "ONLY" or "AS" or "LATERAL";
}

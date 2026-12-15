using System.Globalization;
using System.Text;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// The reads that sample one Oracle UPDATE or DELETE: the target rows' ROWIDs and values before it runs, and the
/// same rows by ROWID after it. Table, alias and condition are the statement's own text, never rewritten.
/// </summary>
/// <param name="Target">The table as written, with its schema when one was written.</param>
/// <param name="Alias">The table alias as written; null when there is none (then none is added).</param>
/// <param name="Condition">The text after WHERE; null when the statement has no WHERE.</param>
/// <param name="HasAfter">True for UPDATE; a DELETE has no rows after.</param>
internal sealed record OracleSamplePlan(string Target, string? Alias, string? Condition, bool HasAfter)
{
    /// <summary>Name of the bind variables of <see cref="AfterQuery"/>, followed by their position.</summary>
    public const string RowIdParameter = "doorman_rid";

    /// <summary>What "<c>ref.*</c>" is qualified with: the alias, or the table as written.</summary>
    private string Reference => Alias ?? Target;

    private string From => Alias is null ? Target : Target + " " + Alias;

    /// <summary>
    /// ROWID (as text) and every column of at most <paramref name="rows"/> rows the statement's condition selects.
    /// The condition is wrapped as written; a line break before the closing parenthesis ends any line comment.
    /// </summary>
    public string BeforeQuery(int rows)
    {
        var limit = rows.ToString(CultureInfo.InvariantCulture);
        return Condition is null
            ? $"SELECT ROWIDTOCHAR(ROWID), {Reference}.* FROM {From} WHERE ROWNUM <= {limit}"
            : $"SELECT ROWIDTOCHAR(ROWID), {Reference}.* FROM {From} WHERE ({Condition}\n) AND ROWNUM <= {limit}";
    }

    /// <summary>ROWID (as text) and every column of the rows whose ROWIDs are bound as :doorman_rid0, :doorman_rid1...</summary>
    public string AfterQuery(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var list = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                list.Append(", ");
            }

            list.Append("CHARTOROWID(:").Append(RowIdParameter).Append(i.ToString(CultureInfo.InvariantCulture)).Append(')');
        }

        return $"SELECT ROWIDTOCHAR(ROWID), {Reference}.* FROM {From} WHERE ROWID IN ({list})";
    }
}

/// <summary>
/// Reads one Oracle UPDATE or DELETE of a single table: <c>UPDATE [schema.]table [alias] SET ... [WHERE ...]</c> or
/// <c>DELETE [FROM] [schema.]table [alias] [WHERE ...]</c>. Database links, partition clauses, subqueries or
/// collections as target, RETURNING and LOG ERRORS give no plan, and the preview keeps the count only.
/// </summary>
internal static class OracleSampleSql
{
    /// <summary>The sample plan of the statement, or null when it is not a plain single-table UPDATE or DELETE.</summary>
    public static OracleSamplePlan? Plan(SqlStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);

        if (statement.Kind is not (StatementKind.Update or StatementKind.Delete))
        {
            return null;
        }

        // A ';' means more than one statement here (the analyzer splits on it): not this planner's case.
        var tokens = SampleSqlTokenizer.Tokenize(statement.Text, DatabaseKind.Oracle);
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
        if (!update && i < tokens.Count && tokens[i].IsWord("FROM"))
        {
            i++;
        }

        var targetStart = i;
        if (!SampleSqlTokenizer.ReadName(tokens, ref i, 2))
        {
            return null;
        }

        var targetEnd = i - 1;
        if (IsKeyword(tokens[targetStart]) || (i < tokens.Count && tokens[i].Kind == SampleTokenKind.Punctuation))
        {
            // ONLY (...), TABLE (...), a subquery, a database link (@) or a partition extension.
            return null;
        }

        int? alias = null;
        if (i < tokens.Count && tokens[i].IsName && !IsKeyword(tokens[i]))
        {
            alias = i;
            i++;
        }

        if (update)
        {
            if (i >= tokens.Count || !tokens[i].IsWord("SET"))
            {
                return null;
            }
        }
        else if (i < tokens.Count && !tokens[i].IsWord("WHERE"))
        {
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

            if (token.IsWord("RETURNING") || token.IsWord("RETURN")
                || (token.IsWord("LOG") && k + 1 < tokens.Count && tokens[k + 1].IsWord("ERRORS")))
            {
                return null;
            }

            if (where < 0 && token.IsWord("WHERE"))
            {
                where = k;
            }
        }

        if (where == tokens.Count - 1)
        {
            return null;
        }

        var text = statement.Text;
        return new OracleSamplePlan(
            text[tokens[targetStart].Start..tokens[targetEnd].End],
            alias is { } a ? text[tokens[a].Start..tokens[a].End] : null,
            where < 0 ? null : text[tokens[where + 1].Start..tokens[^1].End],
            update);
    }

    /// <summary>Words that may follow the target and are not an alias, plus the ones that start an unsupported target.</summary>
    private static bool IsKeyword(SampleToken token) =>
        token.Kind == SampleTokenKind.Word
        && token.Upper is "SET" or "WHERE" or "RETURNING" or "RETURN" or "LOG" or "PARTITION" or "SUBPARTITION"
            or "ONLY" or "TABLE" or "SAMPLE" or "AS";
}

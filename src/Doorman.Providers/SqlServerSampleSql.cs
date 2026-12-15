using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// A SQL Server UPDATE or DELETE with an OUTPUT clause added, so the statement itself returns the rows it changed.
/// </summary>
/// <param name="Text">The statement with the OUTPUT clause, otherwise unchanged.</param>
/// <param name="Target">The target as written (for the trigger check); null for a table variable.</param>
/// <param name="HasAfter">True for UPDATE (deleted.* then inserted.*); false for DELETE (deleted.* only).</param>
internal sealed record SqlServerSamplePlan(string Text, string? Target, bool HasAfter);

/// <summary>
/// Where the OUTPUT clause of the preview sample goes. Only UPDATE and DELETE (INSERT and MERGE keep the count
/// only), optionally after a WITH list of CTEs, with TOP and table hints. The clause is put right after the SET
/// list (UPDATE) or the target and its hints (DELETE), before a top-level FROM, WHERE or OPTION. Anything else,
/// including a statement that already has OUTPUT, gives no plan.
/// </summary>
internal static class SqlServerSampleSql
{
    public const string UpdateOutput = " OUTPUT deleted.*, inserted.*";
    public const string DeleteOutput = " OUTPUT deleted.*";

    /// <summary>The rewritten statement, or null when the OUTPUT clause cannot be placed with certainty.</summary>
    public static SqlServerSamplePlan? Plan(SqlStatement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);

        if (statement.Kind is not (StatementKind.Update or StatementKind.Delete))
        {
            return null;
        }

        // A ';' means more than one statement here (the analyzer splits on it): not this planner's case.
        var tokens = SampleSqlTokenizer.Tokenize(statement.Text, DatabaseKind.SqlServer);
        if (tokens is null || tokens.Count == 0 || tokens.Any(token => token.IsPunctuation(';')))
        {
            return null;
        }

        var update = statement.Kind == StatementKind.Update;
        var main = FindMainKeyword(tokens);
        if (main < 0 || !tokens[main].IsWord(update ? "UPDATE" : "DELETE"))
        {
            return null;
        }

        for (var k = main + 1; k < tokens.Count; k++)
        {
            if (tokens[k].Depth == 0 && tokens[k].IsWord("OUTPUT"))
            {
                return null;
            }
        }

        var i = main + 1;
        if (!SkipTop(tokens, ref i))
        {
            return null;
        }

        if (!update && i < tokens.Count && tokens[i].IsWord("FROM"))
        {
            i++;
        }

        // The target: up to three parts (a fourth is a linked server), or a table variable. A rowset function
        // such as OPENQUERY(...) is refused by the '(' check.
        var targetStart = i;
        if (!SampleSqlTokenizer.ReadName(tokens, ref i, 3) || (i < tokens.Count && tokens[i].IsPunctuation('(')))
        {
            return null;
        }

        var targetEnd = i - 1;
        if (i + 1 < tokens.Count && tokens[i].IsWord("WITH") && tokens[i + 1].IsPunctuation('('))
        {
            i = SampleSqlTokenizer.IndexAfterClose(tokens, i + 1);
            if (i < 0)
            {
                return null;
            }
        }

        int insertAt;
        if (update)
        {
            if (i >= tokens.Count || !tokens[i].IsWord("SET"))
            {
                return null;
            }

            var stop = tokens.Count;
            for (var k = i + 1; k < tokens.Count; k++)
            {
                if (tokens[k].Depth == 0 && IsTrailingClause(tokens[k]))
                {
                    stop = k;
                    break;
                }
            }

            if (stop == i + 1)
            {
                return null;
            }

            insertAt = tokens[stop - 1].End;
        }
        else
        {
            if (i < tokens.Count && !IsTrailingClause(tokens[i]))
            {
                return null;
            }

            insertAt = tokens[i - 1].End;
        }

        var text = statement.Text.Insert(insertAt, update ? UpdateOutput : DeleteOutput);
        var target = statement.Text[tokens[targetStart].Start..tokens[targetEnd].End];
        return new SqlServerSamplePlan(text, target.StartsWith('@') ? null : target, update);
    }

    /// <summary>Index of the UPDATE/DELETE/INSERT/MERGE/SELECT that starts the statement, after any WITH list.</summary>
    private static int FindMainKeyword(IReadOnlyList<SampleToken> tokens)
    {
        if (!tokens[0].IsWord("WITH"))
        {
            return 0;
        }

        for (var k = 1; k < tokens.Count; k++)
        {
            if (tokens[k].Depth == 0 && tokens[k].Kind == SampleTokenKind.Word
                && tokens[k].Upper is "UPDATE" or "DELETE" or "INSERT" or "MERGE" or "SELECT")
            {
                return k;
            }
        }

        return -1;
    }

    /// <summary>Skips "TOP (n) [PERCENT]" when present. False for a TOP without parentheses.</summary>
    private static bool SkipTop(IReadOnlyList<SampleToken> tokens, ref int index)
    {
        if (index >= tokens.Count || !tokens[index].IsWord("TOP"))
        {
            return true;
        }

        if (index + 1 >= tokens.Count || !tokens[index + 1].IsPunctuation('('))
        {
            return false;
        }

        var after = SampleSqlTokenizer.IndexAfterClose(tokens, index + 1);
        if (after < 0)
        {
            return false;
        }

        if (after < tokens.Count && tokens[after].IsWord("PERCENT"))
        {
            after++;
        }

        index = after;
        return true;
    }

    private static bool IsTrailingClause(SampleToken token) =>
        token.IsWord("FROM") || token.IsWord("WHERE") || token.IsWord("OPTION");
}

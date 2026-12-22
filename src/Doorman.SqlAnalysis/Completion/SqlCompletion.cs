using Doorman.Core;

namespace Doorman.SqlAnalysis.Completion;

/// <summary>What a suggestion is: the icon in the list.</summary>
public enum SqlSuggestionKind
{
    Column,
    KeyColumn,
    Table,
    View,
    Synonym,
    Cte,
    Alias,
    Schema,
    Procedure,
    Function,
    Package,
    Join,
    Keyword,
    Snippet,
}

/// <summary>One suggestion.</summary>
/// <param name="Label">What the list shows and what the typed text is compared with.</param>
/// <param name="Insert">What is written, already quoted when the dialect needs it.</param>
/// <param name="Detail">Type, table or schema, shown beside the label; null when there is nothing to add.</param>
/// <param name="IsSnippet"><paramref name="Insert"/> has tab stops ($1, ${2:*}).</param>
public sealed record SqlSuggestion(string Label, string Insert, SqlSuggestionKind Kind, string? Detail = null, bool IsSnippet = false);

/// <summary>What to suggest at a place of the text.</summary>
public sealed record SqlCompletionResult
{
    public static readonly SqlCompletionResult None = new();

    /// <summary>The suggestions replace [<see cref="Start"/>, <see cref="End"/>) of the text.</summary>
    public int Start { get; init; }

    public int End { get; init; }

    /// <summary>Best first.</summary>
    public IReadOnlyList<SqlSuggestion> Items { get; init; } = [];

    /// <summary>There are more, or something needed is not loaded: ask again as the user types.</summary>
    public bool IsIncomplete { get; init; }

    /// <summary>Relations whose columns the answer needed and are not loaded yet.</summary>
    public IReadOnlyList<SqlRelation> Missing { get; init; } = [];
}

/// <summary>
/// Suggestions for a place in a text that is still being written. Pure: it reads the text with the dialect's own tokenizer and
/// the names of a <see cref="SqlCatalog"/>, and never touches the database. Never throws for bad input.
/// </summary>
public static class SqlCompletion
{
    /// <summary>More than this is a script, not something to suggest names in.</summary>
    public const int MaxTextLength = 500_000;

    /// <summary>Suggestions in one answer.</summary>
    public const int MaxItems = 200;

    /// <param name="offset">Where the cursor is.</param>
    /// <param name="automatic">
    /// Asked because of a blank, not by the user: answers only where a name must come next (FROM, JOIN, ON...), so that the list
    /// does not open at every word.
    /// </param>
    public static SqlCompletionResult Complete(string sql, int offset, DatabaseKind dialect, SqlCatalog? catalog, bool automatic = false)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (offset < 0 || offset > sql.Length || sql.Length > MaxTextLength || SqlVocabulary.For(dialect) is not { } vocabulary)
        {
            return SqlCompletionResult.None;
        }

        var read = TolerantSql.Read(sql, dialect);
        return read.IsInTextOrComment(offset)
            ? SqlCompletionResult.None
            : new CompletionRequest(read, offset, vocabulary, catalog ?? Empty, automatic).Run();
    }

    /// <summary>
    /// The relations of the catalog that the text names and whose columns are not loaded: what to load ahead of the questions.
    /// </summary>
    public static IReadOnlyList<SqlRelation> FindUnloaded(string sql, DatabaseKind dialect, SqlCatalog catalog, int limit)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(catalog);
        if (sql.Length > MaxTextLength || SqlVocabulary.For(dialect) is null)
        {
            return [];
        }

        var found = new List<SqlRelation>();
        var tokens = TolerantSql.Read(sql, dialect).Tokens;
        for (var k = 0; k < tokens.Count && found.Count < limit; k++)
        {
            if (!tokens[k].IsIdentifier || (k > 0 && tokens[k - 1].IsPunctuation('.')))
            {
                continue;
            }

            var name = ReferenceCollector.NormalizeIdentifier(tokens[k], dialect);
            var relation = k + 2 < tokens.Count && tokens[k + 1].IsPunctuation('.') && tokens[k + 2].IsIdentifier
                ? catalog.Find([name, ReferenceCollector.NormalizeIdentifier(tokens[k + 2], dialect)]) ?? catalog.Find([name])
                : catalog.Find([name]);
            if (relation is not null && catalog.Follow(relation) is { Shape: null } target && !found.Contains(target))
            {
                found.Add(target);
            }
        }

        return found;
    }

    /// <summary>The schemas the text names (schema.) whose relations are not all in the catalog.</summary>
    public static IReadOnlyList<string> FindIncompleteSchemas(string sql, DatabaseKind dialect, SqlCatalog catalog, int limit)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(catalog);
        if (sql.Length > MaxTextLength || SqlVocabulary.For(dialect) is null)
        {
            return [];
        }

        var tokens = TolerantSql.Read(sql, dialect).Tokens;
        return Enumerable.Range(0, Math.Max(0, tokens.Count - 1))
            .Where(k => tokens[k].IsIdentifier && tokens[k + 1].IsPunctuation('.') && (k == 0 || !tokens[k - 1].IsPunctuation('.')))
            .Select(k => ReferenceCollector.NormalizeIdentifier(tokens[k], dialect))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => catalog.Schemas.FirstOrDefault(schema => string.Equals(schema, name, StringComparison.OrdinalIgnoreCase)))
            .OfType<string>()
            .Where(schema => !catalog.IsComplete(schema))
            .Take(limit)
            .ToArray();
    }

    private static readonly SqlCatalog Empty = new([], [], [], [], []);
}

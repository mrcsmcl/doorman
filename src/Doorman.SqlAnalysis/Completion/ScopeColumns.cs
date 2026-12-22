namespace Doorman.SqlAnalysis.Completion;

/// <summary>A column a source offers. <paramref name="Insert"/> is how it is written.</summary>
internal sealed record ScopeColumn(string Name, string Insert, string? Type, bool IsKey);

/// <summary>
/// The columns of the sources of a query. Null means "not certain", and nothing is offered: a table that is not loaded, a
/// function, a remote object, a PIVOT, or a SELECT * over any of them.
/// </summary>
internal sealed class ScopeColumns(ScopeReader reader, SqlCatalog catalog, SqlVocabulary vocabulary)
{
    /// <summary>Nested subqueries followed to find columns.</summary>
    private const int MaxNesting = 8;

    private static readonly HashSet<string> NotNames = new(StringComparer.Ordinal)
    {
        "END", "NULL", "TRUE", "FALSE", "DATE", "TIMESTAMP", "INTERVAL", "ZONE", "ROW", "ROWS", "ASC", "DESC",
    };

    private static readonly HashSet<string> Operators = new(StringComparer.Ordinal)
    {
        "AND", "OR", "NOT", "LIKE", "ILIKE", "IN", "IS", "BETWEEN", "ESCAPE", "COLLATE", "FROM", "PRIOR", "CONNECT_BY_ROOT",
    };

    /// <summary>MySQL has more of them; the word after one is not an alias.</summary>
    private static readonly HashSet<string> MySqlOperators = new(StringComparer.Ordinal)
    {
        "DIV", "MOD", "XOR", "REGEXP", "RLIKE", "BINARY", "OF",
    };

    private readonly List<SqlRelation> _missing = [];

    /// <summary>Tables whose columns were needed and are not loaded.</summary>
    public IReadOnlyList<SqlRelation> Missing => _missing;

    /// <summary>The table or view behind a source, or null (CTE, derived table, function, unknown name).</summary>
    public SqlRelation? RelationOf(ScopeSource source, IReadOnlyList<ScopeCte> ctes) =>
        source.IsRemote || source.IsFunction || source.IsPivot || source.IsDerived || CteOf(source, ctes) is not null
        || catalog.Find(source.Parts) is not { } relation
            ? null
            : catalog.Follow(relation);

    public SqlTableShape? ShapeOf(SqlRelation relation)
    {
        if (relation.Shape is { } shape)
        {
            return shape;
        }

        if (!_missing.Contains(relation))
        {
            _missing.Add(relation);
        }

        return null;
    }

    public IReadOnlyList<ScopeColumn>? Of(ScopeSource source, IReadOnlyList<ScopeCte> ctes, int nesting = 0)
    {
        if (nesting > MaxNesting || source.IsPivot)
        {
            return null;
        }

        if (source.ColumnNames is { } names)
        {
            return Written(names);
        }

        if (source.IsDerived)
        {
            return OfQuery(new Region(source.BodyFirst, source.BodyEnd, BodyDepth(source.BodyFirst)), ctes, nesting + 1);
        }

        if (source.IsFunction || source.IsRemote)
        {
            return null;
        }

        if (CteOf(source, ctes) is { } cte)
        {
            // A CTE sees the ones before it, and itself only when it is recursive (its first branch does not need it).
            return cte.ColumnNames is { } declared
                ? Written(declared)
                : OfQuery(
                    new Region(cte.BodyFirst, cte.BodyEnd, BodyDepth(cte.BodyFirst)),
                    ctes.Where(other => other.NameToken < cte.NameToken).ToList(),
                    nesting + 1);
        }

        return RelationOf(source, ctes) is { } relation && ShapeOf(relation) is { } shape
            ? shape.Columns.Select(column => new ScopeColumn(column.Name, vocabulary.Write(column.Name), column.Type, column.IsKey)).ToArray()
            : null;
    }

    public static ScopeCte? CteOf(ScopeSource source, IReadOnlyList<ScopeCte> ctes) =>
        source.Parts.Count == 1
            ? ctes.LastOrDefault(cte => string.Equals(cte.Name, source.Parts[0], StringComparison.OrdinalIgnoreCase))
            : null;

    private int BodyDepth(int first) => first < reader.Tokens.Count ? reader.Depth(first - 1) + 1 : 0;

    private IReadOnlyList<ScopeColumn> Written(IEnumerable<Token> names) =>
        names.Select(name => new ScopeColumn(reader.Normalize(name), name.Value, null, false)).ToArray();

    /// <summary>The columns of a query: those of its first branch, which names the ones of a UNION.</summary>
    private List<ScopeColumn>? OfQuery(Region region, IReadOnlyList<ScopeCte> outer, int nesting)
    {
        if (nesting > MaxNesting || region.First >= region.End)
        {
            return null;
        }

        var ctes = outer.Concat(reader.Ctes(region)).ToList();
        var branch = reader.Branch(region, region.First);
        var t = reader.Tokens;
        var k = branch.First;
        while (k < branch.End && !(reader.Depth(k) == region.Depth && t[k].IsWord("SELECT")))
        {
            k++;
        }

        if (k >= branch.End)
        {
            return null;
        }

        k = SkipSelectOptions(k + 1, branch);
        var sources = reader.Sources(branch);
        var columns = new List<ScopeColumn>();
        var first = k;
        for (; k <= branch.End; k++)
        {
            var atDepth = k < branch.End && reader.Depth(k) == region.Depth;
            var ends = k == branch.End
                || (atDepth && (t[k].IsWord("INTO") || (t[k].IsWord("FROM") && !t[k - 1].IsWord("DISTINCT"))));
            if (!ends && !(atDepth && t[k].IsPunctuation(',')))
            {
                continue;
            }

            if (!AddItem(columns, first, k, sources, ctes, nesting))
            {
                return null;
            }

            if (ends)
            {
                break;
            }

            first = k + 1;
        }

        return columns;
    }

    private bool IsOperator(string upper) =>
        Operators.Contains(upper) || (reader.Dialect == Core.DatabaseKind.MySql && MySqlOperators.Contains(upper));

    private int SkipSelectOptions(int k, Region branch)
    {
        var t = reader.Tokens;
        if (reader.IsWordAt(k, branch.End, "ALL") || reader.IsWordAt(k, branch.End, "DISTINCT") || reader.IsWordAt(k, branch.End, "UNIQUE"))
        {
            k++;
            if (reader.IsWordAt(k, branch.End, "ON") && reader.IsPunctuationAt(k + 1, branch.End, '('))
            {
                k = reader.After(k + 1, branch.End);
            }
        }

        while (reader.Dialect == Core.DatabaseKind.MySql && k < branch.End && t[k].Kind == TokenKind.Word
            && SqlVocabulary.MySqlSelectOptions.Contains(t[k].Upper))
        {
            k++;
        }

        if (reader.IsWordAt(k, branch.End, "TOP") && k + 1 < branch.End
            && (t[k + 1].Kind == TokenKind.Number || t[k + 1].IsPunctuation('(') || t[k + 1].Value.StartsWith('@')))
        {
            k = t[k + 1].IsPunctuation('(') ? reader.After(k + 1, branch.End) : k + 2;
            if (reader.IsWordAt(k, branch.End, "PERCENT"))
            {
                k++;
            }

            if (reader.IsWordAt(k, branch.End, "WITH") && reader.IsWordAt(k + 1, branch.End, "TIES"))
            {
                k += 2;
            }
        }

        return k;
    }

    /// <summary>Adds what one item of a select list is called. False when the item may stand for columns that are not known.</summary>
    private bool AddItem(
        List<ScopeColumn> columns, int first, int end, List<ScopeSource> sources, List<ScopeCte> ctes, int nesting)
    {
        var t = reader.Tokens;
        if (first >= end)
        {
            return true;
        }

        var last = t[end - 1];
        if (last.IsPunctuation('*') && (end - first == 1 || t[end - 2].IsPunctuation('.')))
        {
            var qualifier = end - first == 1 ? null : reader.Normalize(t[end - 3 < first ? first : end - 3]);
            foreach (var source in sources.Where(source => !source.IsTarget))
            {
                if (qualifier is not null && !string.Equals(source.Qualifier, qualifier, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Of(source, ctes, nesting + 1) is not { } all)
                {
                    return false;
                }

                columns.AddRange(all);
                if (qualifier is not null)
                {
                    return true;
                }
            }

            return qualifier is null && sources.Count > 0;
        }

        // T-SQL: name = expression.
        if (reader.Dialect == Core.DatabaseKind.SqlServer && end - first > 2 && t[first].IsIdentifier && t[first + 1].IsPunctuation('='))
        {
            columns.Add(new ScopeColumn(reader.Normalize(t[first]), t[first].Value, null, false));
            return true;
        }

        if (!last.IsIdentifier)
        {
            return true; // an expression without a name
        }

        // a.b.c: a column. Anything else that ends in a word is an expression with its alias.
        var isPath = true;
        for (var k = first; k < end; k++)
        {
            isPath &= (k - first) % 2 == 0 ? t[k].IsIdentifier : t[k].IsPunctuation('.');
        }

        if (!isPath)
        {
            var before = t[end - 2];
            var named = before.IsWord("AS") || (before.IsIdentifier && !(before.Kind == TokenKind.Word && IsOperator(before.Upper))) || before.IsPunctuation(')')
                || before.Kind is TokenKind.Text or TokenKind.Number or TokenKind.Parameter;
            if (!named || (last.Kind == TokenKind.Word && NotNames.Contains(last.Upper)))
            {
                return true;
            }

            columns.Add(new ScopeColumn(reader.Normalize(last), last.Value, null, false));
            return true;
        }

        var name = reader.Normalize(last);
        var from = end - first > 1 ? reader.Normalize(t[end - 3]) : null;
        ScopeColumn? column = null;
        foreach (var source in sources)
        {
            if (source.IsTarget || (from is not null && !string.Equals(source.Qualifier, from, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // Only for the type: the name is certain either way, so a table that is not loaded is not asked for.
            var loaded = RelationOf(source, ctes) is not { } relation || relation.Shape is not null;
            column ??= loaded
                ? Of(source, ctes, nesting + 1)?.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                : null;
        }

        columns.Add(new ScopeColumn(name, last.Value, column?.Type, false));
        return true;
    }
}

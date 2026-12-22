using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// The table a SQL Server INSERT, UPDATE, DELETE or MERGE writes. <see cref="Found"/> is false when it could not be
/// read with confidence, and the statement is then refused. <see cref="Name"/> is null for a rowset function target
/// (OPENQUERY...), already a remote object. <see cref="Keywords"/> are the token indexes of the keywords before the
/// target (main keyword, INTO, FROM), which the generic collector must not read again. <see cref="Index"/> is the token the
/// name was read from and <see cref="Plain"/> tells whether it could be a CTE's.
/// </summary>
internal readonly record struct WriteTarget(
    bool Found, string? Name, IReadOnlySet<int> Keywords, int Index = 0, bool Plain = false);

/// <summary>
/// Reads the write target of a SQL Server data-modifying statement from its main keyword:
/// <list type="bullet">
/// <item>INSERT [TOP (n) [PERCENT]] [INTO] target</item>
/// <item>UPDATE [TOP (n) [PERCENT]] target</item>
/// <item>DELETE [TOP (n) [PERCENT]] [FROM] target</item>
/// <item>MERGE [TOP (n) [PERCENT]] [INTO] target</item>
/// </list>
/// An UPDATE or DELETE target that is the alias of exactly one FROM/JOIN source at the statement's own level (same
/// spelling) is that source's table: "DELETE x FROM dbo.T x" writes dbo.T. Otherwise the name is kept as written,
/// which can only add a name, never hide one.
/// </summary>
internal static class SqlServerWriteTarget
{
    private static readonly HashSet<string> RowsetFunctions = new(StringComparer.Ordinal)
    {
        "OPENQUERY", "OPENROWSET", "OPENDATASOURCE",
    };

    public static WriteTarget Find(IReadOnlyList<Token> t, int main, int end, StatementKind kind)
    {
        var keywords = new HashSet<int> { main };
        var notFound = new WriteTarget(false, null, keywords);

        int k = main + 1;
        if (WordAt(t, k, end, "TOP"))
        {
            k++;
            if (k < end && t[k].IsPunctuation('('))
            {
                k = SqlTokenizer.SkipGroup(t, k, end);
                if (k < 0)
                {
                    return notFound;
                }
            }
            else if (k < end && t[k].Kind == TokenKind.Number)
            {
                k++;
            }
            else
            {
                return notFound;
            }

            if (WordAt(t, k, end, "PERCENT"))
            {
                k++;
            }
        }

        string? optional = kind switch
        {
            StatementKind.Insert or StatementKind.Merge => "INTO",
            StatementKind.Delete => "FROM",
            _ => null,
        };
        if (optional is not null && WordAt(t, k, end, optional))
        {
            keywords.Add(k);
            k++;
        }

        if (k + 1 < end && t[k].Kind == TokenKind.Word && RowsetFunctions.Contains(t[k].Upper) && t[k + 1].IsPunctuation('('))
        {
            return new WriteTarget(true, null, keywords);
        }

        string? name = ReferenceCollector.ParseName(t, k, end, DatabaseKind.SqlServer, out int next, out bool plain);
        if (name is null)
        {
            return notFound;
        }

        // INSERT t (columns) is a column list; elsewhere a '(' makes the target a table-valued function.
        if (kind != StatementKind.Insert && next < end && t[next].IsPunctuation('('))
        {
            return notFound;
        }

        if (kind is StatementKind.Update or StatementKind.Delete && plain
            && ResolveAlias(t, next, end, t[main].Depth, name) is { Table: { } table } source)
        {
            return new WriteTarget(true, table, keywords, source.Index, source.Plain);
        }

        return new WriteTarget(true, name, keywords, k, plain);
    }

    /// <summary>The one same-level source aliased <paramref name="name"/>, or null when the name must be kept as written.</summary>
    private static Source? ResolveAlias(IReadOnlyList<Token> t, int start, int end, int depth, string name)
    {
        var matches = ReferenceCollector.SourcesAt(t, start, end, depth, DatabaseKind.SqlServer)
            .Where(source => string.Equals(source.Alias, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches is [{ Table: not null, Alias: { } alias } match] && string.Equals(alias, name, StringComparison.Ordinal)
            ? match
            : null;
    }

    private static bool WordAt(IReadOnlyList<Token> t, int k, int end, string upper) =>
        k >= 0 && k < end && k < t.Count && t[k].IsWord(upper);
}

namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>Replaces values of sensitive columns with "***". Never mutates its input.</summary>
internal static class ColumnMasker
{
    /// <summary>Replacement text for every non-null masked value.</summary>
    public const string Mask = "***";

    /// <summary>Returns a masked copy of <paramref name="result"/>, with <see cref="QueryResult.MaskedColumns"/> filled.</summary>
    public static QueryResult Apply(QueryResult result, IReadOnlyList<string> patterns)
    {
        var maskedIndexes = new List<int>();
        var maskedNames = new List<string>();
        for (var i = 0; i < result.Columns.Count; i++)
        {
            var name = result.Columns[i].Name;
            if (IsMasked(name, patterns))
            {
                maskedIndexes.Add(i);
                maskedNames.Add(name);
            }
        }

        if (maskedIndexes.Count == 0)
        {
            return result with { MaskedColumns = [] };
        }

        var rows = new List<object?[]>(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            var copy = (object?[])row.Clone();
            foreach (var index in maskedIndexes)
            {
                if (index < copy.Length && copy[index] is not null)
                {
                    copy[index] = Mask;
                }
            }

            rows.Add(copy);
        }

        return result with { Rows = rows, MaskedColumns = maskedNames };
    }

    /// <summary>True when the column name matches any pattern ('*' wildcard, case-insensitive, full name).</summary>
    public static bool IsMasked(string columnName, IReadOnlyList<string> patterns) =>
        patterns.Any(pattern => WildcardMatcher.IsMatch(pattern, columnName));
}

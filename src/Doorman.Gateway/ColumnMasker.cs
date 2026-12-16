namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>Replaces values of sensitive columns with "***". Never mutates its input.</summary>
internal static class ColumnMasker
{
    /// <summary>Replacement text for every non-null masked value.</summary>
    public const string Mask = "***";

    /// <summary>
    /// Returns a masked copy of <paramref name="result"/>, with <see cref="QueryResult.MaskedColumns"/> filled:
    /// columns masked by name, then (when <paramref name="valueKinds"/> is set) values masked by their content
    /// in the remaining columns. Columns where some value was masked by content are listed too. Columns named in
    /// <paramref name="revealed"/> (compared with the set's own comparer; the Console's "Revelar") are left as they are,
    /// by name and by content; the AI path never passes it.
    /// </summary>
    public static QueryResult Apply(
        QueryResult result,
        IReadOnlyList<string> patterns,
        SensitiveValueKind valueKinds = SensitiveValueKind.None,
        IReadOnlySet<string>? revealed = null)
    {
        var maskedIndexes = new List<int>();
        var maskedNames = new List<string>();
        var isByName = new bool[result.Columns.Count];
        for (var i = 0; i < result.Columns.Count; i++)
        {
            var name = result.Columns[i].Name;
            if (revealed is not null && revealed.Contains(name))
            {
                // Treated like a column masked by name, so content masking skips it too, but nothing is replaced.
                isByName[i] = true;
                continue;
            }

            if (IsMasked(name, patterns))
            {
                isByName[i] = true;
                maskedIndexes.Add(i);
                maskedNames.Add(name);
            }
        }

        if (maskedIndexes.Count == 0 && valueKinds == SensitiveValueKind.None)
        {
            return result with { MaskedColumns = [] };
        }

        var byContent = new bool[result.Columns.Count];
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

            if (valueKinds != SensitiveValueKind.None)
            {
                for (var i = 0; i < copy.Length && i < isByName.Length; i++)
                {
                    if (isByName[i])
                    {
                        continue;
                    }

                    var replaced = copy[i] switch
                    {
                        null => null,
                        string text => ContentMasker.MaskText(text, valueKinds),
                        var other => ContentMasker.MaskNumber(other, valueKinds),
                    };
                    if (replaced is not null)
                    {
                        copy[i] = replaced;
                        byContent[i] = true;
                    }
                }
            }

            rows.Add(copy);
        }

        for (var i = 0; i < byContent.Length; i++)
        {
            if (byContent[i])
            {
                maskedNames.Add(result.Columns[i].Name);
            }
        }

        return result with { Rows = rows, MaskedColumns = maskedNames };
    }

    /// <summary>True when the column name matches any pattern ('*' wildcard, case-insensitive, full name).</summary>
    public static bool IsMasked(string columnName, IReadOnlyList<string> patterns) =>
        patterns.Any(pattern => WildcardMatcher.IsMatch(pattern, columnName));
}

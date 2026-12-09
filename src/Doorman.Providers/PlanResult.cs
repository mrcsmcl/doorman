using Doorman.Core;

namespace Doorman.Providers;

/// <summary>Shapes the plan text of an EXPLAIN into the result both providers return: one "PLAN" column, one line per row.</summary>
internal static class PlanResult
{
    public const string ColumnName = "PLAN";

    public static QueryResult FromLines(IEnumerable<string> lines) =>
        new()
        {
            Columns = [new ColumnInfo(ColumnName, "text")],
            Rows = lines.Select(static line => new object?[] { line }).ToArray(),
        };
}
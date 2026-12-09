using System.Data.Common;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>Reads one result set into <see cref="QueryResult"/>, honouring the row limit.</summary>
internal static class ResultReader
{
    /// <summary>Reads at most <paramref name="maxRows"/> rows; one extra row is read only to set <see cref="QueryResult.Truncated"/>.</summary>
    public static async Task<QueryResult> ReadAsync(
        DbDataReader reader, int maxRows, Func<DbDataReader, int, object?> readCell, CancellationToken ct)
    {
        var columns = new ColumnInfo[reader.FieldCount];
        for (var i = 0; i < columns.Length; i++)
        {
            columns[i] = new ColumnInfo(reader.GetName(i), reader.GetDataTypeName(i));
        }

        var rows = new List<object?[]>();
        var truncated = false;
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == maxRows)
            {
                truncated = true;
                break;
            }

            var row = new object?[columns.Length];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = readCell(reader, i);
            }

            rows.Add(row);
        }

        return new QueryResult { Columns = columns, Rows = rows, Truncated = truncated };
    }

    /// <summary>Default cell reader: null for DBNull, otherwise the normalized value.</summary>
    public static object? ReadDefaultCell(DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : ValueNormalizer.Normalize(reader.GetValue(index));
}

using System.Data.Common;
using System.Globalization;
using MySqlConnector;

namespace Doorman.Providers;

/// <summary>
/// Reads MySQL cells into the plain types the gateway serializes. Values .NET cannot hold do not fail the result: dates
/// with a zero part ('0000-00-00') and decimals beyond the range of decimal become text.
/// </summary>
internal static class MySqlValues
{
    public static object? ReadCell(DbDataReader reader, int index)
    {
        if (reader.IsDBNull(index))
        {
            return null;
        }

        try
        {
            return Normalize(reader.GetValue(index));
        }
        catch (Exception ex) when (ex is InvalidCastException or OverflowException or NotSupportedException
            or ArgumentOutOfRangeException or FormatException)
        {
            return ReadFallback(reader, index);
        }
    }

    /// <summary>Normalizes a value returned by the driver (see <see cref="ValueNormalizer.Normalize"/>).</summary>
    internal static object? Normalize(object? value) => value switch
    {
        MySqlDateTime { IsValidDateTime: true } date => date.GetDateTime(),
        MySqlDateTime date => FormatInvalidDate(date),
        MySqlDecimal number => number.ToString(),
        ReadOnlyMemory<float> vector => FormatVector(vector.Span),
        float[] vector => FormatVector(vector),
        _ => ValueNormalizer.Normalize(value),
    };

    private static object ReadFallback(DbDataReader reader, int index)
    {
        try
        {
            if (reader is MySqlDataReader mySql)
            {
                return mySql.GetMySqlDecimal(index).ToString();
            }
        }
        catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
        {
            // Falls through to the placeholder.
        }

        return $"<{reader.GetDataTypeName(index)}>";
    }

    /// <summary>A date with a zero year, month or day, as the server prints it.</summary>
    private static string FormatInvalidDate(MySqlDateTime date)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{date.Year:0000}-{date.Month:00}-{date.Day:00}");
        return date.Hour == 0 && date.Minute == 0 && date.Second == 0 && date.Microsecond == 0
            ? text
            : text + string.Create(CultureInfo.InvariantCulture, $" {date.Hour:00}:{date.Minute:00}:{date.Second:00}");
    }

    private static string FormatVector(ReadOnlySpan<float> vector)
    {
        var parts = new string[vector.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = vector[i].ToString(CultureInfo.InvariantCulture);
        }

        return ValueNormalizer.TruncateText("[" + string.Join(',', parts) + "]");
    }
}

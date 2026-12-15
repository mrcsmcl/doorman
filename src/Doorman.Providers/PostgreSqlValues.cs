using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Text;
using NpgsqlTypes;

namespace Doorman.Providers;

/// <summary>
/// Reads PostgreSQL cells into the plain types the gateway serializes. Arrays, bit strings, hstore and intervals
/// with months become text; values .NET cannot hold (numeric beyond decimal, NaN, dates out of range, types Npgsql
/// does not know) fall back to a double or to a placeholder instead of failing the whole result.
/// </summary>
internal static class PostgreSqlValues
{
    public static object? ReadCell(DbDataReader reader, int index)
    {
        if (reader.IsDBNull(index))
        {
            return null;
        }

        object value;
        try
        {
            value = reader.GetValue(index);
        }
        catch (Exception ex) when (IsConversionFailure(ex))
        {
            return ReadFallback(reader, index);
        }

        return Normalize(value);
    }

    /// <summary>Normalizes a value returned by Npgsql (see <see cref="ValueNormalizer.Normalize"/>).</summary>
    internal static object? Normalize(object? value) => value switch
    {
        null or DBNull or string or byte[] or char[] => ValueNormalizer.Normalize(value),
        Array array => ValueNormalizer.TruncateText(FormatArray(array)),
        BitArray bits => FormatBits(bits),
        IDictionary<string, string?> map => ValueNormalizer.TruncateText(FormatHstore(map)),
        NpgsqlInterval interval => FormatInterval(interval),
        _ => ValueNormalizer.Normalize(value),
    };

    private static object? ReadFallback(DbDataReader reader, int index)
    {
        var typeName = reader.GetDataTypeName(index);
        if (typeName == "interval")
        {
            try
            {
                return FormatInterval(reader.GetFieldValue<NpgsqlInterval>(index));
            }
            catch (Exception ex) when (IsConversionFailure(ex))
            {
                // Falls through to the placeholder.
            }
        }

        try
        {
            // numeric beyond the range of decimal, or NaN / Infinity.
            return ValueNormalizer.Normalize(reader.GetFieldValue<double>(index));
        }
        catch (Exception ex) when (IsConversionFailure(ex))
        {
            return $"<{typeName}>";
        }
    }

    private static bool IsConversionFailure(Exception ex) =>
        ex is InvalidCastException or OverflowException or NotSupportedException or ArgumentOutOfRangeException
            or FormatException;

    /// <summary>PostgreSQL array text: {1,2,NULL}, {{1,2},{3,4}}; text elements quoted when needed.</summary>
    internal static string FormatArray(Array array)
    {
        var text = new StringBuilder();
        var indices = new int[array.Rank];
        AppendDimension(array, 0, indices, text);
        return text.ToString();
    }

    private static void AppendDimension(Array array, int dimension, int[] indices, StringBuilder text)
    {
        text.Append('{');
        var lower = array.GetLowerBound(dimension);
        var upper = array.GetUpperBound(dimension);
        for (var i = lower; i <= upper; i++)
        {
            if (i > lower)
            {
                text.Append(',');
            }

            indices[dimension] = i;
            if (dimension + 1 < array.Rank)
            {
                AppendDimension(array, dimension + 1, indices, text);
            }
            else
            {
                text.Append(FormatElement(array.GetValue(indices)));
            }

            if (text.Length > ValueNormalizer.MaxTextLength)
            {
                break;
            }
        }

        text.Append('}');
    }

    private static string FormatElement(object? element)
    {
        var value = Normalize(element);
        switch (value)
        {
            case null:
                return "NULL";
            case string s:
                return s.Length == 0 || s.AsSpan().IndexOfAny("{},\"\\ ") >= 0 || s.Equals("NULL", StringComparison.OrdinalIgnoreCase)
                    ? "\"" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
                    : s;
            case bool flag:
                return flag ? "t" : "f";
            case DateTime dateTime:
                return dateTime.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.');
            case DateTimeOffset offset:
                return offset.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }

    private static string FormatBits(BitArray bits)
    {
        var text = new StringBuilder(bits.Length);
        for (var i = 0; i < bits.Length && i < ValueNormalizer.MaxTextLength; i++)
        {
            text.Append(bits[i] ? '1' : '0');
        }

        return text.ToString();
    }

    private static string FormatHstore(IDictionary<string, string?> map) =>
        string.Join(", ", map.Select(pair => $"\"{pair.Key}\"=>{(pair.Value is null ? "NULL" : "\"" + pair.Value + "\"")}"));

    /// <summary>"1 mon 2 days 03:04:05" style, as PostgreSQL prints intervals by default.</summary>
    private static string FormatInterval(NpgsqlInterval interval)
    {
        var parts = new List<string>(3);
        if (interval.Months != 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{interval.Months} mon{(Math.Abs(interval.Months) == 1 ? string.Empty : "s")}"));
        }

        if (interval.Days != 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{interval.Days} day{(Math.Abs(interval.Days) == 1 ? string.Empty : "s")}"));
        }

        if (interval.Time != 0 || parts.Count == 0)
        {
            // Time is in microseconds and may exceed 24 hours.
            var micro = interval.Time < 0 ? (ulong)(-(interval.Time + 1)) + 1 : (ulong)interval.Time;
            var hours = micro / 3_600_000_000UL;
            var minutes = micro / 60_000_000UL % 60;
            var seconds = micro / 1_000_000UL % 60;
            var fraction = micro % 1_000_000UL;
            var text = string.Create(
                CultureInfo.InvariantCulture,
                $"{(interval.Time < 0 ? "-" : string.Empty)}{hours:00}:{minutes:00}:{seconds:00}");
            if (fraction > 0)
            {
                text += "." + fraction.ToString("000000", CultureInfo.InvariantCulture).TrimEnd('0');
            }

            parts.Add(text);
        }

        return string.Join(' ', parts);
    }
}

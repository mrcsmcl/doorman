namespace Doorman.Gateway;

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Doorman.Core;

/// <summary>
/// Turns Console result sets (already masked by <see cref="ConsoleService"/>) into text: what the grid shows, the text copied
/// to the clipboard, and the CSV and JSON exports. Works on the values the provider normalized (see <see cref="QueryResult"/>).
/// </summary>
public static class ConsoleExport
{
    /// <summary>CSV separator: ';', which spreadsheets in pt-BR expect (',' is the decimal separator there).</summary>
    public const char CsvSeparator = ';';

    private static readonly SearchValues<char> CsvSpecial = SearchValues.Create([CsvSeparator, '"', '\r', '\n']);

    private static readonly JsonWriterOptions JsonOptions = new()
    {
        Indented = true,

        // A file for people and tools, not HTML: accents and symbols are written as they are.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The text of a value as the grid shows it, in <paramref name="culture"/>: null stays null (SQL NULL); dates as
    /// dd/MM/yyyy HH:mm:ss (with the fraction when there is one); numbers without thousands separators.
    /// </summary>
    public static string? Display(object? value, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return value switch
        {
            null or DBNull => null,
            string text => text,
            bool flag => flag ? "true" : "false",
            DateTime moment => moment.ToString(moment.Ticks % TimeSpan.TicksPerSecond == 0 ? "dd/MM/yyyy HH:mm:ss" : "dd/MM/yyyy HH:mm:ss.FFFFFFF", culture),
            DateTimeOffset moment => moment.ToString(moment.Ticks % TimeSpan.TicksPerSecond == 0 ? "dd/MM/yyyy HH:mm:ss zzz" : "dd/MM/yyyy HH:mm:ss.FFFFFFF zzz", culture),
            TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture),
            double number => number.ToString("R", culture),
            float number => number.ToString("R", culture),
            IFormattable formattable => formattable.ToString(null, culture),
            _ => Convert.ToString(value, culture),
        };
    }

    /// <summary>
    /// Rows [<paramref name="from"/>, <paramref name="to"/>] (inclusive, clamped) with a header line, columns separated by tab
    /// and lines by CRLF, as spreadsheets paste them. Tabs and line breaks inside values become spaces; NULL is empty.
    /// </summary>
    public static string ToText(QueryResult result, int from, int to, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(result);
        var builder = new StringBuilder();
        builder.AppendJoin('\t', result.Columns.Select(column => Flat(column.Name))).Append("\r\n");
        if (result.Rows.Count == 0)
        {
            return builder.ToString();
        }

        from = Math.Clamp(from, 0, result.Rows.Count - 1);
        to = Math.Clamp(to, from, result.Rows.Count - 1);
        for (var i = from; i <= to; i++)
        {
            var row = result.Rows[i];
            for (var c = 0; c < result.Columns.Count; c++)
            {
                if (c > 0)
                {
                    builder.Append('\t');
                }

                builder.Append(Flat(Display(c < row.Length ? row[c] : null, culture) ?? string.Empty));
            }

            builder.Append("\r\n");
        }

        return builder.ToString();
    }

    /// <summary>
    /// CSV (RFC 4180 quoting, <see cref="CsvSeparator"/>, CRLF) with a header line. Values as the grid shows them; NULL is an
    /// empty field. Fields with the separator, quotes, line breaks or blanks at the ends are quoted.
    /// </summary>
    public static string ToCsv(QueryResult result, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(result);
        var builder = new StringBuilder();
        builder.AppendJoin(CsvSeparator, result.Columns.Select(column => CsvField(column.Name))).Append("\r\n");
        foreach (var row in result.Rows)
        {
            for (var c = 0; c < result.Columns.Count; c++)
            {
                if (c > 0)
                {
                    builder.Append(CsvSeparator);
                }

                builder.Append(CsvField(Display(c < row.Length ? row[c] : null, culture) ?? string.Empty));
            }

            builder.Append("\r\n");
        }

        return builder.ToString();
    }

    /// <summary>
    /// JSON: an array with one object per row, keys in column order (a repeated name gets "_2", "_3"...). Numbers stay
    /// numbers, NULL is null, dates are ISO 8601, intervals "d.hh:mm:ss".
    /// </summary>
    public static string ToJson(QueryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var names = UniqueNames(result.Columns);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, JsonOptions))
        {
            writer.WriteStartArray();
            foreach (var row in result.Rows)
            {
                writer.WriteStartObject();
                for (var c = 0; c < names.Count; c++)
                {
                    writer.WritePropertyName(names[c]);
                    WriteJsonValue(writer, c < row.Length ? row[c] : null);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null or DBNull:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case long or int or short or byte:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case double number when double.IsFinite(number):
                writer.WriteNumberValue(number);
                break;
            case float number when float.IsFinite(number):
                writer.WriteNumberValue(number);
                break;
            case DateTime moment:
                writer.WriteStringValue(moment.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture));
                break;
            case DateTimeOffset moment:
                writer.WriteStringValue(moment.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture));
                break;
            case TimeSpan span:
                writer.WriteStringValue(span.ToString("c", CultureInfo.InvariantCulture));
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    private static List<string> UniqueNames(IReadOnlyList<ColumnInfo> columns)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>(columns.Count);
        foreach (var column in columns)
        {
            var name = column.Name.Length == 0 ? "column" : column.Name;
            var candidate = name;
            for (var n = 2; !used.Add(candidate); n++)
            {
                candidate = name + "_" + n.ToString(CultureInfo.InvariantCulture);
            }

            names.Add(candidate);
        }

        return names;
    }

    private static string CsvField(string text)
    {
        var quote = text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]))
            || text.AsSpan().IndexOfAny(CsvSpecial) >= 0;
        return quote ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    private static string Flat(string text) =>
        text.AsSpan().IndexOfAny('\t', '\r', '\n') < 0
            ? text
            : text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
}

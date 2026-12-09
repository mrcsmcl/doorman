using System.Globalization;

namespace Doorman.Providers;

/// <summary>Converts raw ADO.NET values to the plain types the gateway and the MCP layer serialize.</summary>
internal static class ValueNormalizer
{
    /// <summary>Longest text returned to the AI. Longer values are cut and end with an ellipsis.</summary>
    public const int MaxTextLength = 4000;

    private const string Ellipsis = "…";

    /// <summary>Normalizes one value. Output is null, string, bool, long, decimal, double, DateTime, DateTimeOffset or TimeSpan.</summary>
    public static object? Normalize(object? value)
    {
        switch (value)
        {
            case null:
            case DBNull:
                return null;
            case string text:
                return TruncateText(text);
            case bool flag:
                return flag;
            case long number:
                return number;
            case int number:
                return (long)number;
            case short number:
                return (long)number;
            case sbyte number:
                return (long)number;
            case byte number:
                return (long)number;
            case ushort number:
                return (long)number;
            case uint number:
                return (long)number;
            case ulong number:
                return number <= long.MaxValue ? (object)(long)number : (decimal)number;
            case decimal number:
                return number;
            case double number:
                return NormalizeDouble(number);
            case float number:
                return NormalizeDouble(number);
            case DateTime dateTime:
                return dateTime;
            case DateTimeOffset dateTimeOffset:
                return dateTimeOffset;
            case TimeSpan timeSpan:
                return timeSpan;
            case Guid guid:
                return guid.ToString("D", CultureInfo.InvariantCulture);
            case byte[] bytes:
                return BinaryPlaceholder(bytes.Length);
            case char[] chars:
                return TruncateText(new string(chars));
            case char character:
                return character.ToString();
            default:
                // Provider-specific types (for example Oracle TIMESTAMP WITH TIME ZONE) become their text form.
                return TruncateText(value.ToString() ?? string.Empty);
        }
    }

    /// <summary>Placeholder for binary data: the AI gets the size, never the bytes.</summary>
    public static string BinaryPlaceholder(long length) =>
        $"<binary {length.ToString(CultureInfo.InvariantCulture)} bytes>";

    /// <summary>Cuts text to <see cref="MaxTextLength"/> characters and appends an ellipsis when it was cut.</summary>
    public static string TruncateText(string text) =>
        text.Length <= MaxTextLength ? text : text[..MaxTextLength] + Ellipsis;

    private static object NormalizeDouble(double number) =>
        double.IsFinite(number) ? number : number.ToString(CultureInfo.InvariantCulture);
}

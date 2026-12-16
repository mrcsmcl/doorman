namespace Doorman.Gateway;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Doorman.Core;

/// <summary>
/// Turns what the AI sent into the typed values a saved query declares, or says what is wrong. The values are
/// only ever bound by the provider; nothing here builds SQL.
/// </summary>
public static class SavedQueryBinder
{
    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
    ];

    /// <summary>
    /// Values for every declared parameter, in declaration order. A parameter the caller left out (or sent as
    /// null) takes its default; without one it is null when optional. Returns the problem, in English for the AI,
    /// when a required parameter is missing, one is not declared, or a value does not fit its type.
    /// </summary>
    public static (Dictionary<string, object?>? Values, string? Error) Bind(
        SavedQuery query, IReadOnlyDictionary<string, object?> supplied)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(supplied);

        var declared = query.Parameters.ToDictionary(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in supplied.Keys)
        {
            if (!declared.ContainsKey(name))
            {
                return (null, GatewayMessages.SavedQueryUnknownParameter(query.Name, name));
            }
        }

        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in query.Parameters)
        {
            object? raw = null;
            foreach (var (name, value) in supplied)
            {
                if (string.Equals(name, parameter.Name, StringComparison.OrdinalIgnoreCase))
                {
                    raw = value;
                    break;
                }
            }

            if (raw is null)
            {
                if (!string.IsNullOrEmpty(parameter.DefaultValue))
                {
                    raw = parameter.DefaultValue;
                }
                else if (parameter.Required)
                {
                    return (null, GatewayMessages.SavedQueryMissingParameter(query.Name, parameter.Name));
                }
                else
                {
                    values[parameter.Name] = null;
                    continue;
                }
            }

            if (!TryConvert(parameter.Type, raw, out var typed))
            {
                return (null, GatewayMessages.SavedQueryWrongType(query.Name, parameter.Name, parameter.Type));
            }

            values[parameter.Name] = typed;
        }

        return (values, null);
    }

    /// <summary>True when the text is a valid value of the type (used to check a default value).</summary>
    public static bool IsValidText(SavedQueryParameterType type, string text) => TryConvert(type, text, out _);

    /// <summary>SHA-256 of the SQL text, as kept in <see cref="SavedQuery.ApprovedSqlHash"/>.</summary>
    public static byte[] HashSql(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return SHA256.HashData(Encoding.UTF8.GetBytes(sql));
    }

    /// <summary>
    /// True when the query runs without asking: the user switched approval off and the SQL is still the one
    /// whose hash was recorded then.
    /// </summary>
    public static bool SkipsApproval(SavedQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.SkipApproval
            && query.ApprovedSqlHash is { } approved
            && CryptographicOperations.FixedTimeEquals(approved, HashSql(query.Sql));
    }

    private static bool TryConvert(SavedQueryParameterType type, object raw, out object? value)
    {
        value = null;
        switch (type)
        {
            case SavedQueryParameterType.Text:
                if (raw is string text)
                {
                    value = text;
                    return true;
                }

                return false;

            case SavedQueryParameterType.Number:
                return TryConvertNumber(raw, out value);

            case SavedQueryParameterType.Date:
                return TryConvertDate(raw, out value);

            default:
                return false;
        }
    }

    private static bool TryConvertNumber(object raw, out object? value)
    {
        value = null;
        switch (raw)
        {
            case byte or short or int or long:
                value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                return true;
            case decimal number:
                value = number;
                return true;
            case double number when double.IsFinite(number):
                return TryFromDouble(number, out value);
            case float number when float.IsFinite(number):
                return TryFromDouble(number, out value);
            case string text when decimal.TryParse(
                text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                value = Math.Truncate(parsed) == parsed && parsed is >= long.MinValue and <= long.MaxValue
                    ? (object)(long)parsed
                    : parsed;
                return true;
            default:
                return false;
        }
    }

    private static bool TryFromDouble(double number, out object? value)
    {
        value = null;
        if (Math.Abs(number) >= 7.9e27)
        {
            return false;
        }

        var converted = (decimal)number;
        value = Math.Truncate(converted) == converted && converted is >= long.MinValue and <= long.MaxValue
            ? (object)(long)converted
            : converted;
        return true;
    }

    private static bool TryConvertDate(object raw, out object? value)
    {
        value = null;
        switch (raw)
        {
            case DateTime moment:
                value = moment;
                return true;
            case DateTimeOffset moment:
                value = moment.DateTime;
                return true;
            case string text when DateTime.TryParseExact(
                text.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }
}

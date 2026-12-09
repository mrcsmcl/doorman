using System.Data.Common;
using System.Globalization;

namespace Doorman.Providers;

/// <summary>Null-safe getters for metadata columns.</summary>
internal static class DbReaderExtensions
{
    public static string? GetStringOrNull(this DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);

    public static int? GetIntOrNull(this DbDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : Convert.ToInt32(reader.GetValue(index), CultureInfo.InvariantCulture);
}

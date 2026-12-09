using System.Data.Common;
using Oracle.ManagedDataAccess.Client;
using Oracle.ManagedDataAccess.Types;

namespace Doorman.Providers;

/// <summary>Reads Oracle cells that need provider-specific handling before normalization.</summary>
internal static class OracleValues
{
    /// <summary>Reads one cell of an Oracle result set. Nulls come back as null.</summary>
    public static object? ReadCell(DbDataReader reader, int index)
    {
        if (reader.IsDBNull(index))
        {
            return null;
        }

        var typeName = reader.GetDataTypeName(index).ToUpperInvariant();
        var fieldType = reader.GetFieldType(index);

        if (typeName is "DECIMAL" or "NUMBER" || fieldType == typeof(decimal) || fieldType == typeof(OracleDecimal))
        {
            try
            {
                return reader.GetDecimal(index);
            }
            catch (Exception ex) when (ex is OverflowException or InvalidCastException)
            {
                // NUMBER values outside the decimal range keep their exact digits as text.
                return ((OracleDataReader)reader).GetOracleDecimal(index).ToString();
            }
        }

        if (typeName is "CLOB" or "NCLOB")
        {
            return ValueNormalizer.Normalize(reader.GetString(index));
        }

        if (typeName is "BLOB" or "RAW" or "LONGRAW" or "LONG RAW")
        {
            return ValueNormalizer.BinaryPlaceholder(reader.GetBytes(index, 0, null, 0, 0));
        }

        return ValueNormalizer.Normalize(reader.GetValue(index));
    }
}

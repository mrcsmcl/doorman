using System.Globalization;
using Doorman.Core;

namespace Doorman.Providers;

public sealed partial class SqlServerProvider
{
    private const string FindColumnsSql = """
        SELECT TOP (@max_results) s.name, o.name, c.name, t.name, c.max_length, c.precision, c.scale
        FROM sys.columns c
        JOIN sys.objects o ON o.object_id = c.object_id AND o.type IN ('U', 'V') AND o.is_ms_shipped = 0
        JOIN sys.schemas s ON s.schema_id = o.schema_id
        JOIN sys.types t ON t.user_type_id = c.user_type_id
        WHERE c.name LIKE @pattern
        """;

    /// <summary>Programmable objects that have a definition. The definition is NULL when the module is encrypted.</summary>
    private const string SourceSql = """
        SELECT s.name, o.name, o.type, m.definition
        FROM sys.sql_modules m
        JOIN sys.objects o ON o.object_id = m.object_id
        JOIN sys.schemas s ON s.schema_id = o.schema_id
        WHERE s.name = @schema AND o.name = @name AND o.type IN ('V', 'P', 'FN', 'IF', 'TF', 'TR')
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ColumnMatch>> FindColumnsAsync(
        ConnectionProfile profile, string? password, string pattern, string? schema, int limit,
        CancellationToken cancellationToken)
    {
        var (sql, parameters) = BuildFindColumnsQuery(pattern, schema, limit);
        await using var connection = await OpenAsync(profile, password, cancellationToken);
        return await MetadataQuery.ListAsync(
            connection,
            sql,
            parameters,
            r => new ColumnMatch(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                FormatColumnType(r.GetString(3), Convert.ToInt32(r.GetValue(4), CultureInfo.InvariantCulture),
                    Convert.ToInt32(r.GetValue(5), CultureInfo.InvariantCulture),
                    Convert.ToInt32(r.GetValue(6), CultureInfo.InvariantCulture))),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ObjectSource?> GetSourceAsync(
        ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken)
    {
        var name = TableNameParser.Parse(objectName, DatabaseKind.SqlServer);
        await using var connection = await OpenAsync(profile, password, cancellationToken);

        var schema = name.Schema
            ?? await MetadataQuery.ScalarAsync(connection, "SELECT SCHEMA_NAME()", [], cancellationToken) as string;
        if (schema is null)
        {
            return null;
        }

        var found = await MetadataQuery.ListAsync(
            connection,
            SourceSql,
            [("@schema", schema), ("@name", name.Name)],
            r => (Schema: r.GetString(0), Name: r.GetString(1), Type: r.GetString(2).Trim(), Definition: r.GetStringOrNull(3)),
            cancellationToken);
        if (found.Count == 0)
        {
            return null;
        }

        var match = found[0];
        var definition = match.Definition;
        return new ObjectSource
        {
            Schema = match.Schema,
            Name = match.Name,
            Type = ObjectTypeName(match.Type),
            Lines = definition is null ? [] : SplitDefinition(definition),
            IsEncrypted = definition is null,
        };
    }

    /// <summary>The sys.columns query for <see cref="FindColumnsAsync"/>. Pattern and schema are bound, never concatenated.</summary>
    internal static (string Sql, IReadOnlyList<(string Name, object? Value)> Parameters) BuildFindColumnsQuery(
        string pattern, string? schema, int limit)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be at least 1.");
        }

        var sql = FindColumnsSql;
        var parameters = new List<(string Name, object? Value)> { ("@max_results", limit), ("@pattern", pattern) };
        if (schema is not null)
        {
            sql += " AND s.name = @schema";
            parameters.Add(("@schema", schema));
        }

        sql += " ORDER BY s.name, o.name, c.column_id";
        return (sql, parameters);
    }

    /// <summary>Data type as the AI reads it: nvarchar(50), decimal(10,2), varbinary(max).</summary>
    internal static string FormatColumnType(string typeName, int maxLength, int precision, int scale)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (typeName)
        {
            case "char" or "varchar" or "binary" or "varbinary":
                return maxLength == -1 ? $"{typeName}(max)" : string.Create(inv, $"{typeName}({maxLength})");
            case "nchar" or "nvarchar":
                // max_length counts bytes; two per character.
                return maxLength == -1 ? $"{typeName}(max)" : string.Create(inv, $"{typeName}({maxLength / 2})");
            case "decimal" or "numeric":
                return string.Create(inv, $"{typeName}({precision},{scale})");
            case "datetime2" or "datetimeoffset" or "time":
                return string.Create(inv, $"{typeName}({scale})");
            default:
                return typeName;
        }
    }

    /// <summary>Maps the sys.objects type code to the names used in <see cref="ObjectSource.Type"/>.</summary>
    internal static string ObjectTypeName(string typeCode) => typeCode switch
    {
        "V" => "VIEW",
        "P" => "PROCEDURE",
        "TR" => "TRIGGER",
        _ => "FUNCTION",
    };

    /// <summary>Splits a module definition into lines without their line terminators.</summary>
    internal static IReadOnlyList<string> SplitDefinition(string definition) =>
        definition.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
}

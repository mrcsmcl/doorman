using System.Data.Common;
using System.Globalization;
using System.Text;
using Doorman.Core;

namespace Doorman.Providers;

public sealed partial class SqlServerProvider
{
    private const string ListTablesSql = """
        SELECT TOP (@max_results) t.TABLE_SCHEMA, t.TABLE_NAME, t.TABLE_TYPE, CAST(ep.value AS nvarchar(4000))
        FROM INFORMATION_SCHEMA.TABLES t
        LEFT JOIN sys.extended_properties ep
          ON ep.class = 1
         AND ep.major_id = OBJECT_ID(QUOTENAME(t.TABLE_SCHEMA) + N'.' + QUOTENAME(t.TABLE_NAME))
         AND ep.minor_id = 0
         AND ep.name = N'MS_Description'
        WHERE t.TABLE_NAME LIKE @name_filter
        """;

    private const string FindTableSql = """
        SELECT t.TABLE_SCHEMA, t.TABLE_NAME, t.TABLE_TYPE
        FROM INFORMATION_SCHEMA.TABLES t
        WHERE t.TABLE_SCHEMA = @schema AND t.TABLE_NAME = @name
        """;

    private const string TableCommentSql = """
        SELECT CAST(ep.value AS nvarchar(4000))
        FROM sys.extended_properties ep
        WHERE ep.class = 1
          AND ep.major_id = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@name))
          AND ep.minor_id = 0
          AND ep.name = N'MS_Description'
        """;

    private const string ColumnsSql = """
        SELECT c.COLUMN_NAME, c.DATA_TYPE, c.IS_NULLABLE, c.CHARACTER_MAXIMUM_LENGTH,
               c.NUMERIC_PRECISION, c.NUMERIC_SCALE, CAST(ep.value AS nvarchar(4000))
        FROM INFORMATION_SCHEMA.COLUMNS c
        LEFT JOIN sys.columns sc
          ON sc.object_id = OBJECT_ID(QUOTENAME(c.TABLE_SCHEMA) + N'.' + QUOTENAME(c.TABLE_NAME))
         AND sc.name = c.COLUMN_NAME
        LEFT JOIN sys.extended_properties ep
          ON ep.class = 1 AND ep.major_id = sc.object_id AND ep.minor_id = sc.column_id AND ep.name = N'MS_Description'
        WHERE c.TABLE_SCHEMA = @schema AND c.TABLE_NAME = @name
        ORDER BY c.ORDINAL_POSITION
        """;

    private const string PrimaryKeySql = """
        SELECT col.name
        FROM sys.key_constraints kc
        JOIN sys.index_columns ic ON ic.object_id = kc.parent_object_id AND ic.index_id = kc.unique_index_id
        JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
        WHERE kc.type = 'PK' AND kc.parent_object_id = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@name))
        ORDER BY ic.key_ordinal
        """;

    private const string ForeignKeysSql = """
        SELECT fk.name, pc.name, SCHEMA_NAME(rt.schema_id), rt.name, rc.name
        FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
        JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
        JOIN sys.objects rt ON rt.object_id = fkc.referenced_object_id
        JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
        WHERE fk.parent_object_id = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@name))
        ORDER BY fk.name, fkc.constraint_column_id
        """;

    private const string IndexesSql = """
        SELECT i.name, i.is_unique, col.name
        FROM sys.indexes i
        JOIN sys.index_columns ic
          ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
        JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
        WHERE i.object_id = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@name))
          AND i.index_id > 0
          AND i.name IS NOT NULL
        ORDER BY i.name, ic.key_ordinal
        """;

    /// <summary>Server-level and database-level checks. Each expression returns 1 when the user has it.</summary>
    private static readonly (string Finding, string Expression)[] PrivilegeChecks =
    [
        ("server role sysadmin", "IS_SRVROLEMEMBER('sysadmin')"),
        ("database role db_owner", "IS_ROLEMEMBER('db_owner')"),
        ("database role db_datawriter", "IS_ROLEMEMBER('db_datawriter')"),
        ("database role db_ddladmin", "IS_ROLEMEMBER('db_ddladmin')"),
        ("permission INSERT", "HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'INSERT')"),
        ("permission UPDATE", "HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'UPDATE')"),
        ("permission DELETE", "HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'DELETE')"),
        ("permission ALTER", "HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER')"),
        ("permission EXECUTE", "HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'EXECUTE')"),
        ("permission CREATE TABLE", "HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE')"),
    ];

    /// <inheritdoc />
    public async Task<IReadOnlyList<TableInfo>> ListTablesAsync(
        ConnectionProfile profile,
        string? password,
        string? schema,
        string? nameFilter,
        int maxResults,
        CancellationToken cancellationToken)
    {
        if (maxResults < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "maxResults must be at least 1.");
        }

        var sql = new StringBuilder(ListTablesSql);
        var parameters = new List<(string Name, object? Value)>
        {
            ("@max_results", maxResults),
            ("@name_filter", nameFilter ?? "%"),
        };
        if (schema is not null)
        {
            sql.Append(" AND t.TABLE_SCHEMA = @schema");
            parameters.Add(("@schema", schema));
        }

        sql.Append(" ORDER BY t.TABLE_SCHEMA, t.TABLE_NAME");

        await using var connection = await OpenAsync(profile, password, cancellationToken);
        return await MetadataQuery.ListAsync(
            connection,
            sql.ToString(),
            parameters,
            r => new TableInfo(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2) == "BASE TABLE" ? "TABLE" : "VIEW",
                r.GetStringOrNull(3)),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<TableDescription?> DescribeTableAsync(
        ConnectionProfile profile, string? password, string table, CancellationToken cancellationToken)
    {
        var name = TableNameParser.Parse(table, DatabaseKind.SqlServer);
        await using var connection = await OpenAsync(profile, password, cancellationToken);

        var requestedSchema = name.Schema;
        if (requestedSchema is null)
        {
            requestedSchema = await MetadataQuery.ScalarAsync(connection, "SELECT SCHEMA_NAME()", [], cancellationToken) as string;
            if (requestedSchema is null)
            {
                return null;
            }
        }

        var found = await MetadataQuery.ListAsync(
            connection,
            FindTableSql,
            [("@schema", requestedSchema), ("@name", name.Name)],
            r => new TableRef(r.GetString(0), r.GetString(1), r.GetString(2)),
            cancellationToken);
        if (found.Count == 0)
        {
            return null;
        }

        // Use the stored spelling of the names, not the typed one.
        var match = found[0];
        var parameters = QualifiedName(match.Schema, match.Name);

        var comment = await MetadataQuery.ScalarAsync(connection, TableCommentSql, parameters, cancellationToken) as string;
        var columns = await MetadataQuery.ListAsync(connection, ColumnsSql, parameters, ReadColumn, cancellationToken);
        var primaryKey = await MetadataQuery.ListAsync(
            connection, PrimaryKeySql, parameters, r => r.GetString(0), cancellationToken);
        var foreignKeyRows = await MetadataQuery.ListAsync(
            connection,
            ForeignKeysSql,
            parameters,
            r => new ForeignKeyRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)),
            cancellationToken);
        var indexRows = await MetadataQuery.ListAsync(
            connection,
            IndexesSql,
            parameters,
            r => new IndexRow(r.GetString(0), r.GetBoolean(1), r.GetString(2)),
            cancellationToken);

        var foreignKeys = foreignKeyRows
            .GroupBy(r => r.Name)
            .Select(g => new ForeignKeyDescription(
                g.Key,
                g.Select(r => r.Column).ToList(),
                $"{g.First().RefSchema}.{g.First().RefTable}",
                g.Select(r => r.RefColumn).ToList()))
            .ToList();

        var indexes = indexRows
            .GroupBy(r => r.Name)
            .Select(g => new IndexDescription(g.Key, g.Select(r => r.Column).ToList(), g.First().IsUnique))
            .ToList();

        return new TableDescription
        {
            Schema = match.Schema,
            Name = match.Name,
            Type = match.Type == "BASE TABLE" ? "TABLE" : "VIEW",
            Comment = comment,
            Columns = columns,
            PrimaryKey = primaryKey,
            ForeignKeys = foreignKeys,
            Indexes = indexes,
        };
    }

    /// <inheritdoc />
    public async Task<PrivilegeReport> CheckPrivilegesAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(profile, password, cancellationToken);

        var selectList = string.Join(", ", PrivilegeChecks.Select((check, i) => $"{check.Expression} AS check_{i}"));
        var findings = new List<string>();

        using var command = DbCommands.Create(connection, $"SELECT {selectList}", MetadataQuery.TimeoutSeconds);
        using var registration = DbCommands.CancelOnCancellation(command, cancellationToken);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            for (var i = 0; i < PrivilegeChecks.Length; i++)
            {
                if (!reader.IsDBNull(i) && Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture) == 1)
                {
                    findings.Add(PrivilegeChecks[i].Finding);
                }
            }
        }

        return new PrivilegeReport
        {
            CanWrite = findings.Count > 0,
            Findings = findings,
            ServerVersion = connection.ServerVersion,
        };
    }

    private static IReadOnlyList<(string Name, object? Value)> QualifiedName(string schema, string name) =>
        [("@schema", schema), ("@name", name)];

    private static ColumnDescription ReadColumn(DbDataReader r) => new()
    {
        Name = r.GetString(0),
        DataType = r.GetString(1),
        IsNullable = r.GetString(2) == "YES",
        Length = r.GetIntOrNull(3),
        Precision = r.GetIntOrNull(4),
        Scale = r.GetIntOrNull(5),
        Comment = r.GetStringOrNull(6),
    };

    private sealed record TableRef(string Schema, string Name, string Type);

    private sealed record ForeignKeyRow(string Name, string Column, string RefSchema, string RefTable, string RefColumn);

    private sealed record IndexRow(string Name, bool IsUnique, string Column);
}

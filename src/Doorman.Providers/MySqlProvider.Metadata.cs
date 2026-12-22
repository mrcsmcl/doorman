using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// Metadata from information_schema, which shows only what the user can see. A MySQL database is the schema here; a name
/// without one is looked up in the connection's database. Filters are bound, never concatenated.
/// </summary>
public sealed partial class MySqlProvider
{
    private const string UserSchemaFilter = "NOT IN ('information_schema', 'mysql', 'performance_schema', 'sys')";

    internal const string ListTablesSql = $"""
        SELECT t.TABLE_SCHEMA, t.TABLE_NAME, t.TABLE_TYPE, t.TABLE_COMMENT
        FROM information_schema.TABLES t
        WHERE LOWER(t.TABLE_NAME) LIKE LOWER(@filter)
          AND ((@schema IS NULL AND t.TABLE_SCHEMA {UserSchemaFilter}) OR t.TABLE_SCHEMA = @schema)
        ORDER BY t.TABLE_SCHEMA, t.TABLE_NAME
        LIMIT @limit
        """;

    private const string FindTableSql = """
        SELECT t.TABLE_SCHEMA, t.TABLE_NAME, t.TABLE_TYPE, t.TABLE_COMMENT
        FROM information_schema.TABLES t
        WHERE t.TABLE_SCHEMA = COALESCE(@schema, DATABASE()) AND t.TABLE_NAME = @name
        """;

    private const string ColumnsSql = """
        SELECT c.COLUMN_NAME, c.COLUMN_TYPE, c.IS_NULLABLE, c.CHARACTER_MAXIMUM_LENGTH, c.NUMERIC_PRECISION, c.NUMERIC_SCALE,
               c.COLUMN_COMMENT
        FROM information_schema.COLUMNS c
        WHERE c.TABLE_SCHEMA = @schema AND c.TABLE_NAME = @name
        ORDER BY c.ORDINAL_POSITION
        """;

    private const string ForeignKeysSql = """
        SELECT k.CONSTRAINT_NAME, k.COLUMN_NAME, k.REFERENCED_TABLE_SCHEMA, k.REFERENCED_TABLE_NAME, k.REFERENCED_COLUMN_NAME
        FROM information_schema.KEY_COLUMN_USAGE k
        WHERE k.TABLE_SCHEMA = @schema AND k.TABLE_NAME = @name AND k.REFERENCED_TABLE_NAME IS NOT NULL
        ORDER BY k.CONSTRAINT_NAME, k.ORDINAL_POSITION
        """;

    /// <summary>Key columns of each index; the expression parts of functional indexes (no column) are left out.</summary>
    private const string IndexesSql = """
        SELECT s.INDEX_NAME, s.NON_UNIQUE, s.COLUMN_NAME
        FROM information_schema.STATISTICS s
        WHERE s.TABLE_SCHEMA = @schema AND s.TABLE_NAME = @name AND s.COLUMN_NAME IS NOT NULL
        ORDER BY s.INDEX_NAME, s.SEQ_IN_INDEX
        """;

    /// <summary>Privileges that change neither data nor structure. Any other one counts as able to write.</summary>
    private static readonly HashSet<string> ReadPrivileges = new(StringComparer.OrdinalIgnoreCase)
    {
        "USAGE", "SELECT", "SHOW VIEW", "SHOW DATABASES", "SHOW_ROUTINE", "SHOW CREATE ROUTINE", "PROCESS", "LOCK TABLES",
        "CREATE TEMPORARY TABLES", "EXECUTE", "REPLICATION CLIENT", "REPLICATION SLAVE", "BINLOG MONITOR", "SLAVE MONITOR",
        "REPLICA MONITOR",
    };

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

        await using var connection = await OpenAsync(profile, password, readOnly: true, cancellationToken);
        return await MetadataQuery.ListAsync(
            connection,
            ListTablesSql,
            [("@filter", nameFilter ?? "%"), ("@schema", schema), ("@limit", maxResults)],
            ReadTable,
            cancellationToken,
            PrepareCommand);
    }

    /// <inheritdoc />
    public async Task<TableDescription?> DescribeTableAsync(
        ConnectionProfile profile, string? password, string table, CancellationToken cancellationToken)
    {
        var name = TableNameParser.Parse(table, DatabaseKind.MySql);
        await using var connection = await OpenAsync(profile, password, readOnly: true, cancellationToken);

        var found = await MetadataQuery.ListAsync(
            connection,
            FindTableSql,
            [("@schema", name.Schema), ("@name", name.Name)],
            ReadTable,
            cancellationToken,
            PrepareCommand);

        // The catalog may compare without case even where names are case-sensitive: the exact name wins.
        var match = found.Find(t => t.Name == name.Name) ?? found.FirstOrDefault();
        if (match is null)
        {
            return null;
        }

        IReadOnlyList<(string Name, object? Value)> parameters = [("@schema", match.Schema), ("@name", match.Name)];
        var columns = await MetadataQuery.ListAsync(
            connection, ColumnsSql, parameters, ReadColumn, cancellationToken, PrepareCommand);
        var foreignKeyRows = await MetadataQuery.ListAsync(
            connection,
            ForeignKeysSql,
            parameters,
            r => (Name: r.GetString(0), Column: r.GetString(1), RefSchema: r.GetString(2), RefTable: r.GetString(3), RefColumn: r.GetString(4)),
            cancellationToken,
            PrepareCommand);
        var indexRows = await MetadataQuery.ListAsync(
            connection,
            IndexesSql,
            parameters,
            r => (Name: r.GetString(0), IsUnique: r.GetIntOrNull(1) == 0, Column: r.GetString(2)),
            cancellationToken,
            PrepareCommand);

        return new TableDescription
        {
            Schema = match.Schema,
            Name = match.Name,
            Type = match.Type,
            Comment = match.Comment,
            Columns = columns,
            PrimaryKey = indexRows.Where(r => r.Name == "PRIMARY").Select(r => r.Column).ToList(),
            ForeignKeys = foreignKeyRows
                .GroupBy(r => r.Name)
                .Select(g => new ForeignKeyDescription(
                    g.Key,
                    g.Select(r => r.Column).ToList(),
                    $"{g.First().RefSchema}.{g.First().RefTable}",
                    g.Select(r => r.RefColumn).ToList()))
                .ToList(),
            Indexes = indexRows
                .GroupBy(r => r.Name)
                .Select(g => new IndexDescription(g.Key, g.Select(r => r.Column).ToList(), g.First().IsUnique))
                .ToList(),
        };
    }

    /// <summary>
    /// Privileges of SHOW GRANTS that let the user change data or structure. A granted role is not opened: its privileges
    /// count only when the server lists them.
    /// </summary>
    /// <inheritdoc />
    public async Task<PrivilegeReport> CheckPrivilegesAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(profile, password, readOnly: true, cancellationToken);
        var grants = await MetadataQuery.ListAsync(
            connection, "SHOW GRANTS", [], r => r.GetString(0), cancellationToken);
        var findings = grants.Select(WritePrivileges).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return new PrivilegeReport
        {
            CanWrite = findings.Count > 0,
            Findings = findings,
            ServerVersion = connection.ServerVersion,
        };
    }

    /// <summary>
    /// "privilege INSERT, UPDATE on `sales`.*" for a GRANT line that lets the user write; null otherwise. Only privilege and
    /// object names are used: the line may also carry the account and, on older servers, a password hash.
    /// </summary>
    internal static string? WritePrivileges(string grant)
    {
        if (Grant().Match(grant) is not { Success: true } match)
        {
            return null; // GRANT role TO user
        }

        var privileges = ColumnList().Replace(match.Groups["privileges"].Value, string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(privilege => !ReadPrivileges.Contains(privilege) && privilege != "PROXY")
            .ToList();
        if (grant.TrimEnd().EndsWith("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase)
            && match.Groups["privileges"].Value != "PROXY")
        {
            privileges.Add("GRANT OPTION");
        }

        return privileges.Count == 0 ? null : $"privilege {string.Join(", ", privileges)} on {match.Groups["object"].Value}";
    }

    [GeneratedRegex(@"^GRANT (?<privileges>.+?) ON (?<object>(?:`(?:[^`]|``)*`|[^`])+?) TO ", RegexOptions.CultureInvariant)]
    private static partial Regex Grant();

    /// <summary>The columns of a column privilege: SELECT (`a`, `b`).</summary>
    [GeneratedRegex(@"\s*\((?:`(?:[^`]|``)*`|[^`)])*\)", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnList();

    /// <summary>information_schema's TABLE_TYPE as <see cref="TableInfo.Type"/>.</summary>
    internal static string RelationType(string tableType) =>
        tableType.Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? "VIEW" : "TABLE";

    private static TableInfo ReadTable(DbDataReader r)
    {
        var type = RelationType(r.GetString(2));
        return new TableInfo(r.GetString(0), r.GetString(1), type, type == "VIEW" ? null : NullIfEmpty(r.GetStringOrNull(3)));
    }

    private static ColumnDescription ReadColumn(DbDataReader r)
    {
        // LONGTEXT is longer than an int can say; its length tells nothing anyway.
        var length = r.IsDBNull(3) ? null : (decimal?)Convert.ToDecimal(r.GetValue(3), CultureInfo.InvariantCulture);
        return new ColumnDescription
        {
            Name = r.GetString(0),
            DataType = r.GetString(1),
            IsNullable = string.Equals(r.GetString(2), "YES", StringComparison.OrdinalIgnoreCase),
            Length = length <= int.MaxValue ? (int)length : null,
            Precision = r.GetIntOrNull(4),
            Scale = r.GetIntOrNull(5),
            Comment = NullIfEmpty(r.GetStringOrNull(6)),
        };
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;
}

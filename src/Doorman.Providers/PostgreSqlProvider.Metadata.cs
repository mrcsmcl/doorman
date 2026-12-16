using System.Data.Common;
using System.Globalization;
using System.Text;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>
/// Metadata from pg_catalog (and information_schema for privileges), with positional parameters. Lists only
/// relations the user holds some privilege on, as information_schema does; names match with ILIKE.
/// </summary>
public sealed partial class PostgreSqlProvider
{
    /// <summary>Tables (r), partitioned tables (p), foreign tables (f), views (v) and materialized views (m).</summary>
    private const string RelationKinds = "('r', 'p', 'f', 'v', 'm')";

    /// <summary>Keeps user schemas only: no pg_catalog, information_schema, TOAST or temporary schemas.</summary>
    private const string UserSchemaFilter =
        "n.nspname <> ALL (ARRAY['pg_catalog', 'information_schema']) AND n.nspname !~ '^pg_(toast|temp_)'";

    private const string AnyTablePrivilege = "'SELECT, INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER'";

    private const string ListTablesSql = $"""
        SELECT n.nspname, c.relname, c.relkind::text, pg_catalog.obj_description(c.oid, 'pg_class')
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN {RelationKinds}
          AND c.relname ILIKE $1
          AND pg_catalog.has_table_privilege(c.oid, {AnyTablePrivilege})
        """;

    /// <summary>$1: the name as to_regclass reads it ("schema"."name", or "name" through the search path).</summary>
    private const string FindTableSql = $"""
        SELECT n.nspname, c.relname, c.relkind::text, pg_catalog.obj_description(c.oid, 'pg_class'), c.oid
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        WHERE c.oid = pg_catalog.to_regclass($1)
          AND c.relkind IN {RelationKinds}
          AND pg_catalog.has_table_privilege(c.oid, {AnyTablePrivilege})
        """;

    private const string ColumnsSql = """
        SELECT a.attname, pg_catalog.format_type(a.atttypid, a.atttypmod), NOT a.attnotnull,
               CASE WHEN a.atttypid IN (1042, 1043) AND a.atttypmod > 4 THEN a.atttypmod - 4 END,
               CASE WHEN a.atttypid = 1700 AND a.atttypmod > 4 THEN ((a.atttypmod - 4) >> 16) & 65535 END,
               CASE WHEN a.atttypid = 1700 AND a.atttypmod > 4 THEN (a.atttypmod - 4) & 65535 END,
               pg_catalog.col_description(a.attrelid, a.attnum)
        FROM pg_catalog.pg_attribute a
        WHERE a.attrelid = $1::oid AND a.attnum > 0 AND NOT a.attisdropped
        ORDER BY a.attnum
        """;

    private const string PrimaryKeySql = """
        SELECT a.attname
        FROM pg_catalog.pg_constraint k
        CROSS JOIN LATERAL pg_catalog.unnest(k.conkey) WITH ORDINALITY AS u(attnum, ord)
        JOIN pg_catalog.pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = u.attnum
        WHERE k.conrelid = $1::oid AND k.contype = 'p'
        ORDER BY u.ord
        """;

    private const string ForeignKeysSql = """
        SELECT k.conname, a.attname, rn.nspname, rc.relname, ra.attname
        FROM pg_catalog.pg_constraint k
        CROSS JOIN LATERAL ROWS FROM (pg_catalog.unnest(k.conkey), pg_catalog.unnest(k.confkey))
            WITH ORDINALITY AS u(attnum, refnum, ord)
        JOIN pg_catalog.pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = u.attnum
        JOIN pg_catalog.pg_class rc ON rc.oid = k.confrelid
        JOIN pg_catalog.pg_namespace rn ON rn.oid = rc.relnamespace
        JOIN pg_catalog.pg_attribute ra ON ra.attrelid = k.confrelid AND ra.attnum = u.refnum
        WHERE k.conrelid = $1::oid AND k.contype = 'f'
        ORDER BY k.conname, u.ord
        """;

    /// <summary>Key columns of each index; expression columns (attnum 0) and INCLUDE columns are left out.</summary>
    private const string IndexesSql = """
        SELECT ic.relname, i.indisunique, a.attname
        FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
        CROSS JOIN LATERAL pg_catalog.unnest(i.indkey) WITH ORDINALITY AS u(attnum, ord)
        JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = u.attnum
        WHERE i.indrelid = $1::oid AND u.ord <= i.indnkeyatts
        ORDER BY ic.relname, u.ord
        """;

    /// <summary>Role attributes and privileges that let the user change data or structure; one boolean per finding.</summary>
    private const string PrivilegesSql = $"""
        SELECT r.rolsuper, r.rolcreaterole, r.rolcreatedb,
               pg_catalog.has_database_privilege(pg_catalog.current_database(), 'CREATE'),
               EXISTS (SELECT 1 FROM pg_catalog.pg_namespace n
                       WHERE {UserSchemaFilter} AND pg_catalog.has_schema_privilege(n.oid, 'CREATE')),
               EXISTS (SELECT 1 FROM pg_catalog.pg_class c
                       JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                       WHERE c.relkind IN ('r', 'p', 'f') AND {UserSchemaFilter}
                         AND pg_catalog.has_table_privilege(c.oid, 'INSERT, UPDATE, DELETE, TRUNCATE'))
        FROM pg_catalog.pg_roles r
        WHERE r.rolname = current_user
        """;

    /// <summary>Predefined roles that write anywhere, read or write server files, or run server programs.</summary>
    private const string WriterRolesSql = """
        SELECT g.rolname
        FROM pg_catalog.pg_roles g
        WHERE g.rolname IN ('pg_write_all_data', 'pg_write_server_files', 'pg_execute_server_program')
          AND pg_catalog.pg_has_role(g.oid, 'MEMBER')
        ORDER BY g.rolname
        """;

    private static readonly string[] PrivilegeFindings =
    [
        "attribute SUPERUSER",
        "attribute CREATEROLE",
        "attribute CREATEDB",
        "privilege CREATE on the database",
        "privilege CREATE on a schema",
        "privilege INSERT/UPDATE/DELETE/TRUNCATE on a table",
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
        var (sql, parameters) = BuildListTablesQuery(schema, nameFilter, maxResults);
        await using var connection = await OpenAsync(profile, password, cancellationToken);
        return await MetadataQuery.ListAsync(
            connection,
            sql,
            parameters,
            r => new TableInfo(r.GetString(0), r.GetString(1), RelationType(r.GetString(2)), r.GetStringOrNull(3)),
            cancellationToken);
    }

    /// <summary>The pg_class query for <see cref="ListTablesAsync"/>. Filters are bound, never concatenated.</summary>
    internal static (string Sql, IReadOnlyList<(string Name, object? Value)> Parameters) BuildListTablesQuery(
        string? schema, string? nameFilter, int maxResults)
    {
        if (maxResults < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxResults), "maxResults must be at least 1.");
        }

        var sql = new StringBuilder(ListTablesSql);
        var parameters = new List<(string Name, object? Value)> { (string.Empty, nameFilter ?? "%") };
        if (schema is not null)
        {
            sql.Append(" AND n.nspname = $2");
            parameters.Add((string.Empty, schema));
        }
        else
        {
            sql.Append(" AND ").Append(UserSchemaFilter);
        }

        sql.Append(" ORDER BY n.nspname, c.relname LIMIT $")
            .Append((parameters.Count + 1).ToString(CultureInfo.InvariantCulture));
        parameters.Add((string.Empty, maxResults));
        return (sql.ToString(), parameters);
    }

    /// <inheritdoc />
    public async Task<TableDescription?> DescribeTableAsync(
        ConnectionProfile profile, string? password, string table, CancellationToken cancellationToken)
    {
        var name = TableNameParser.Parse(table, DatabaseKind.PostgreSql);
        await using var connection = await OpenAsync(profile, password, cancellationToken);

        var found = await MetadataQuery.ListAsync(
            connection,
            FindTableSql,
            [(string.Empty, PostgreSqlNames.QuoteQualified(name.Schema, name.Name))],
            r => new TableRef(r.GetString(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), (uint)r.GetValue(4)),
            cancellationToken);
        if (found.Count == 0)
        {
            return null;
        }

        var match = found[0];
        IReadOnlyList<(string Name, object? Value)> parameters = [(string.Empty, (long)match.Oid)]; // Npgsql binds no uint without a type: send bigint, cast to oid in SQL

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
            Type = RelationType(match.Kind),
            Comment = match.Comment,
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
        var findings = new List<string>();

        using (var command = DbCommands.Create(connection, PrivilegesSql, MetadataQuery.TimeoutSeconds))
        using (var registration = DbCommands.CancelOnCancellation(command, cancellationToken))
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                for (var i = 0; i < PrivilegeFindings.Length; i++)
                {
                    if (!reader.IsDBNull(i) && reader.GetBoolean(i))
                    {
                        findings.Add(PrivilegeFindings[i]);
                    }
                }
            }
        }

        var roles = await MetadataQuery.ListAsync(connection, WriterRolesSql, [], r => r.GetString(0), cancellationToken);
        findings.AddRange(roles.Select(role => $"role {role}"));

        return new PrivilegeReport
        {
            CanWrite = findings.Count > 0,
            Findings = findings,
            ServerVersion = connection.ServerVersion,
        };
    }

    /// <summary>pg_class.relkind as <see cref="TableInfo.Type"/>: views and materialized views are VIEW.</summary>
    internal static string RelationType(string relkind) => relkind is "v" or "m" ? "VIEW" : "TABLE";

    private static ColumnDescription ReadColumn(DbDataReader r) => new()
    {
        Name = r.GetString(0),
        DataType = r.GetString(1),
        IsNullable = r.GetBoolean(2),
        Length = r.GetIntOrNull(3),
        Precision = r.GetIntOrNull(4),
        Scale = r.GetIntOrNull(5),
        Comment = r.GetStringOrNull(6),
    };

    private sealed record TableRef(string Schema, string Name, string Kind, string? Comment, uint Oid);

    private sealed record ForeignKeyRow(string Name, string Column, string RefSchema, string RefTable, string RefColumn);

    private sealed record IndexRow(string Name, bool IsUnique, string Column);
}

using System.Data.Common;
using System.Globalization;
using System.Text;
using Doorman.Core;

namespace Doorman.Providers;

public sealed partial class OracleProvider
{
    private const string ListTablesSql = """
        SELECT o.owner, o.object_name, o.object_type, c.comments
        FROM (SELECT t.owner, t.table_name AS object_name, 'TABLE' AS object_type FROM all_tables t
              UNION ALL
              SELECT v.owner, v.view_name, 'VIEW' FROM all_views v) o
        LEFT JOIN all_tab_comments c ON c.owner = o.owner AND c.table_name = o.object_name
        WHERE o.object_name NOT LIKE 'BIN$%'
        """;

    private const string ObjectsNamedSql = """
        SELECT o.owner, o.object_name, o.object_type,
               CASE WHEN o.owner = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') THEN 1 ELSE 0 END AS is_current
        FROM (SELECT t.owner, t.table_name AS object_name, 'TABLE' AS object_type FROM all_tables t
              UNION ALL
              SELECT v.owner, v.view_name, 'VIEW' FROM all_views v) o
        WHERE o.object_name = :name
        """;

    private const string SynonymTargetsSql = """
        SELECT s.table_owner, s.table_name
        FROM all_synonyms s
        WHERE s.synonym_name = :name
          AND s.db_link IS NULL
          AND (s.owner = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') OR s.owner = 'PUBLIC')
        ORDER BY CASE WHEN s.owner = 'PUBLIC' THEN 1 ELSE 0 END
        """;

    private const string ColumnsSql = """
        SELECT c.column_name, c.data_type, c.nullable, c.data_length, c.data_precision, c.data_scale, cc.comments
        FROM all_tab_columns c
        LEFT JOIN all_col_comments cc ON cc.owner = c.owner AND cc.table_name = c.table_name AND cc.column_name = c.column_name
        WHERE c.owner = :owner AND c.table_name = :name
        ORDER BY c.column_id
        """;

    private const string PrimaryKeySql = """
        SELECT cc.column_name
        FROM all_constraints c
        JOIN all_cons_columns cc ON cc.owner = c.owner AND cc.constraint_name = c.constraint_name AND cc.table_name = c.table_name
        WHERE c.owner = :owner AND c.table_name = :name AND c.constraint_type = 'P'
        ORDER BY cc.position
        """;

    private const string ForeignKeysSql = """
        SELECT c.constraint_name, cc.column_name, r.owner, r.table_name, rc.column_name
        FROM all_constraints c
        JOIN all_cons_columns cc ON cc.owner = c.owner AND cc.constraint_name = c.constraint_name AND cc.table_name = c.table_name
        JOIN all_constraints r ON r.owner = c.r_owner AND r.constraint_name = c.r_constraint_name
        JOIN all_cons_columns rc ON rc.owner = r.owner AND rc.constraint_name = r.constraint_name AND rc.position = cc.position
        WHERE c.owner = :owner AND c.table_name = :name AND c.constraint_type = 'R'
        ORDER BY c.constraint_name, cc.position
        """;

    private const string IndexesSql = """
        SELECT i.index_name, i.uniqueness, ic.column_name
        FROM all_indexes i
        JOIN all_ind_columns ic ON ic.index_owner = i.owner AND ic.index_name = i.index_name
        WHERE i.table_owner = :owner AND i.table_name = :name
        ORDER BY i.index_name, ic.column_position
        """;

    private const string TabPrivilegeCountSql = """
        SELECT (SELECT COUNT(*) FROM user_tab_privs WHERE privilege IN ('INSERT', 'UPDATE', 'DELETE'))
             + (SELECT COUNT(*) FROM role_tab_privs
                WHERE privilege IN ('INSERT', 'UPDATE', 'DELETE')
                  AND role IN (SELECT role FROM session_roles))
        FROM dual
        """;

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
        var parameters = new List<(string Name, object? Value)>();
        if (schema is null)
        {
            sql.Append(" AND o.owner = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')");
        }
        else
        {
            sql.Append(" AND o.owner = :owner");
            parameters.Add(("owner", schema.ToUpperInvariant()));
        }

        sql.Append(" AND o.object_name LIKE :name_filter ORDER BY o.owner, o.object_name FETCH FIRST :max_results ROWS ONLY");
        parameters.Add(("name_filter", (nameFilter ?? "%").ToUpperInvariant()));
        parameters.Add(("max_results", maxResults));

        await using var connection = await OpenAsync(profile, password, cancellationToken);
        return await MetadataQuery.ListAsync(
            connection,
            sql.ToString(),
            parameters,
            r => new TableInfo(r.GetString(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3)),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<TableDescription?> DescribeTableAsync(
        ConnectionProfile profile, string? password, string table, CancellationToken cancellationToken)
    {
        var name = TableNameParser.Parse(table, DatabaseKind.Oracle);
        await using var connection = await OpenAsync(profile, password, cancellationToken);

        var target = name.Schema is null
            ? await ResolveUnqualifiedAsync(connection, name.Name, cancellationToken)
            : (await ListObjectsAsync(connection, name.Name, name.Schema, cancellationToken)).FirstOrDefault();
        if (target is null)
        {
            return null;
        }

        var parameters = OwnerAndName(target.Owner, target.Name);
        var comment = await MetadataQuery.ScalarAsync(
            connection,
            "SELECT comments FROM all_tab_comments WHERE owner = :owner AND table_name = :name",
            parameters,
            cancellationToken) as string;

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
            r => new IndexRow(r.GetString(0), r.GetString(1), r.GetString(2)),
            cancellationToken);

        var foreignKeys = foreignKeyRows
            .GroupBy(r => r.Name)
            .Select(g => new ForeignKeyDescription(
                g.Key,
                g.Select(r => r.Column).ToList(),
                $"{g.First().RefOwner}.{g.First().RefTable}",
                g.Select(r => r.RefColumn).ToList()))
            .ToList();

        var indexes = indexRows
            .GroupBy(r => r.Name)
            .Select(g => new IndexDescription(
                g.Key,
                g.Select(r => r.Column).ToList(),
                g.First().Uniqueness == "UNIQUE"))
            .ToList();

        return new TableDescription
        {
            Schema = target.Owner,
            Name = target.Name,
            Type = target.Type,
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
        var findings = new List<string>();

        var privileges = await MetadataQuery.ListAsync(
            connection, "SELECT privilege FROM session_privs", [], r => r.GetString(0), cancellationToken);
        findings.AddRange(privileges.Where(OraclePrivilegeRules.IsWritePrivilege));

        var roles = await MetadataQuery.ListAsync(
            connection, "SELECT role FROM session_roles", [], r => r.GetString(0), cancellationToken);
        findings.AddRange(roles.Where(OraclePrivilegeRules.IsWriteRole).Select(role => $"role {role.ToUpperInvariant()}"));

        var tabPrivileges = Convert.ToInt64(
            await MetadataQuery.ScalarAsync(connection, TabPrivilegeCountSql, [], cancellationToken),
            CultureInfo.InvariantCulture);
        if (tabPrivileges > 0)
        {
            findings.Add($"INSERT/UPDATE/DELETE on {tabPrivileges} objects");
        }

        var ownedTables = Convert.ToInt64(
            await MetadataQuery.ScalarAsync(connection, "SELECT COUNT(*) FROM user_tables", [], cancellationToken),
            CultureInfo.InvariantCulture);
        if (ownedTables > 0)
        {
            findings.Add($"owns {ownedTables} tables");
        }

        return new PrivilegeReport
        {
            CanWrite = findings.Count > 0,
            Findings = findings,
            ServerVersion = connection.ServerVersion,
        };
    }

    /// <summary>
    /// Finds an unqualified table name: the current schema first, then the only owner, then a synonym
    /// (private or PUBLIC). Null when nothing matches.
    /// </summary>
    private static async Task<ObjectRef?> ResolveUnqualifiedAsync(
        DbConnection connection, string name, CancellationToken ct)
    {
        var candidates = await ListObjectsAsync(connection, name, null, ct);

        var current = candidates.FirstOrDefault(c => c.IsCurrent);
        if (current is not null)
        {
            return current;
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        var synonymTargets = await MetadataQuery.ListAsync(
            connection,
            SynonymTargetsSql,
            [("name", name)],
            r => (Owner: r.GetString(0), Name: r.GetString(1)),
            ct);
        foreach (var target in synonymTargets)
        {
            var resolved = (await ListObjectsAsync(connection, target.Name, target.Owner, ct)).FirstOrDefault();
            if (resolved is not null)
            {
                return resolved;
            }
        }

        if (candidates.Count > 1)
        {
            throw new InvalidOperationException("The table name exists in several schemas. Use SCHEMA.TABLE.");
        }

        return null;
    }

    private static async Task<List<ObjectRef>> ListObjectsAsync(
        DbConnection connection, string name, string? owner, CancellationToken ct)
    {
        var sql = owner is null ? ObjectsNamedSql : ObjectsNamedSql + " AND o.owner = :owner";
        var parameters = new List<(string Name, object? Value)> { ("name", name) };
        if (owner is not null)
        {
            parameters.Add(("owner", owner));
        }

        return await MetadataQuery.ListAsync(
            connection,
            sql,
            parameters,
            r => new ObjectRef(r.GetString(0), r.GetString(1), r.GetString(2), r.GetIntOrNull(3) == 1),
            ct);
    }

    private static IReadOnlyList<(string Name, object? Value)> OwnerAndName(string owner, string name) =>
        [("owner", owner), ("name", name)];

    private static ColumnDescription ReadColumn(DbDataReader r) => new()
    {
        Name = r.GetString(0),
        DataType = r.GetString(1),
        IsNullable = r.GetString(2) == "Y",
        Length = r.GetIntOrNull(3),
        Precision = r.GetIntOrNull(4),
        Scale = r.GetIntOrNull(5),
        Comment = r.GetStringOrNull(6),
    };

    private sealed record ObjectRef(string Owner, string Name, string Type, bool IsCurrent);

    private sealed record ForeignKeyRow(string Name, string Column, string RefOwner, string RefTable, string RefColumn);

    private sealed record IndexRow(string Name, string Uniqueness, string Column);
}

using System.Globalization;
using System.Text;
using Doorman.Core;

namespace Doorman.Providers;

public sealed partial class PostgreSqlProvider
{
    private const string FindColumnsSql = $"""
        SELECT n.nspname, c.relname, a.attname, pg_catalog.format_type(a.atttypid, a.atttypmod)
        FROM pg_catalog.pg_attribute a
        JOIN pg_catalog.pg_class c ON c.oid = a.attrelid AND c.relkind IN {RelationKinds}
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        WHERE a.attnum > 0 AND NOT a.attisdropped
          AND a.attname ILIKE $1
          AND pg_catalog.has_column_privilege(c.oid, a.attnum, 'SELECT, INSERT, UPDATE, REFERENCES')
        """;

    /// <summary>
    /// Views and materialized views (pg_get_viewdef), functions and procedures (pg_get_functiondef; aggregates have
    /// no definition) and triggers (pg_get_triggerdef) named $1, in the schema filter appended by the caller. The
    /// schema's place in the search path orders the matches when no schema was given.
    /// </summary>
    private const string SourceSql = """
        SELECT * FROM (
            SELECT n.nspname AS schema_name, c.relname AS object_name, 'VIEW' AS object_type,
                   pg_catalog.pg_get_viewdef(c.oid, true) AS definition, 1 AS type_order, c.oid::int8 AS object_order,
                   pg_catalog.array_position(pg_catalog.current_schemas(false), n.nspname) AS path_order
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('v', 'm') AND c.relname = $1
            UNION ALL
            SELECT n.nspname, p.proname, CASE p.prokind WHEN 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END,
                   pg_catalog.pg_get_functiondef(p.oid), 2, p.oid::int8,
                   pg_catalog.array_position(pg_catalog.current_schemas(false), n.nspname)
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            WHERE p.prokind IN ('f', 'p', 'w') AND p.proname = $1
            UNION ALL
            SELECT n.nspname, t.tgname, 'TRIGGER', pg_catalog.pg_get_triggerdef(t.oid, true), 3, t.oid::int8,
                   pg_catalog.array_position(pg_catalog.current_schemas(false), n.nspname)
            FROM pg_catalog.pg_trigger t
            JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE NOT t.tgisinternal AND t.tgname = $1
        ) o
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
            r => new ColumnMatch(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)),
            cancellationToken);
    }

    /// <summary>
    /// Source of a view, function, procedure or trigger. Without a schema, the first schema of the search path that
    /// has the name wins. Every overload of a function is returned, one definition after the other.
    /// </summary>
    /// <inheritdoc />
    public async Task<ObjectSource?> GetSourceAsync(
        ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken)
    {
        var name = TableNameParser.Parse(objectName, DatabaseKind.PostgreSql);
        var (sql, parameters) = BuildSourceQuery(name.Schema, name.Name);
        await using var connection = await OpenAsync(profile, password, cancellationToken);

        var found = await MetadataQuery.ListAsync(
            connection,
            sql,
            parameters,
            r => (Schema: r.GetString(0), Name: r.GetString(1), Type: r.GetString(2), Definition: r.GetStringOrNull(3)),
            cancellationToken);
        if (found.Count == 0)
        {
            return null;
        }

        var first = found[0];
        var definitions = found
            .Where(row => row.Schema == first.Schema && row.Type == first.Type)
            .Select(row => (row.Definition ?? string.Empty).TrimEnd())
            .ToList();

        return new ObjectSource
        {
            Schema = first.Schema,
            Name = first.Name,
            Type = first.Type,
            Lines = SplitDefinition(string.Join("\n\n", definitions)),
            IsEncrypted = false,
        };
    }

    /// <summary>The pg_attribute query for <see cref="FindColumnsAsync"/>. Pattern and schema are bound, never concatenated.</summary>
    internal static (string Sql, IReadOnlyList<(string Name, object? Value)> Parameters) BuildFindColumnsQuery(
        string pattern, string? schema, int limit)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be at least 1.");
        }

        var sql = new StringBuilder(FindColumnsSql);
        var parameters = new List<(string Name, object? Value)> { (string.Empty, pattern) };
        if (schema is not null)
        {
            sql.Append(" AND n.nspname = $2");
            parameters.Add((string.Empty, schema));
        }
        else
        {
            sql.Append(" AND ").Append(UserSchemaFilter);
        }

        sql.Append(" ORDER BY n.nspname, c.relname, a.attnum LIMIT $")
            .Append((parameters.Count + 1).ToString(CultureInfo.InvariantCulture));
        parameters.Add((string.Empty, limit));
        return (sql.ToString(), parameters);
    }

    /// <summary>The source query for <see cref="GetSourceAsync"/>: one schema, or the schemas of the search path.</summary>
    internal static (string Sql, IReadOnlyList<(string Name, object? Value)> Parameters) BuildSourceQuery(
        string? schema, string name)
    {
        if (schema is not null)
        {
            return (SourceSql + " WHERE o.schema_name = $2 ORDER BY o.type_order, o.object_order",
                [(string.Empty, name), (string.Empty, schema)]);
        }

        return (SourceSql + " WHERE o.path_order IS NOT NULL ORDER BY o.path_order, o.type_order, o.object_order",
            [(string.Empty, name)]);
    }

    /// <summary>Splits a definition into lines without their line terminators.</summary>
    internal static IReadOnlyList<string> SplitDefinition(string definition) =>
        definition.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
}

namespace Doorman.Gateway;

using System.Text;
using Doorman.Core;

/// <summary>
/// The catalog queries behind the suggestions of the Console, one set per engine: a new engine is one more subclass and one
/// more line in <see cref="For"/>. All of them only read the catalog. They are meant to be light: names first, for the
/// schemas of the search path and then for the others; columns and keys only for the tables asked for.
/// </summary>
internal abstract class ConsoleCatalogQueries
{
    // Kinds of a name, as the queries return them.
    public const string Table = "T";
    public const string View = "V";
    public const string Synonym = "S";
    public const string Procedure = "P";
    public const string Function = "F";
    public const string TableFunction = "X";
    public const string Package = "K";

    private const string SchemaParameter = "doorman_schema";

    /// <summary>Null when the engine has no suggestions.</summary>
    public static ConsoleCatalogQueries? For(DatabaseKind kind) => kind switch
    {
        DatabaseKind.Oracle => new Oracle(),
        DatabaseKind.SqlServer => new SqlServer(),
        DatabaseKind.PostgreSql => new PostgreSql(),
        DatabaseKind.MySql => new MySql(),
        _ => null,
    };

    /// <summary>Rows of (schema), in the order an unqualified name is looked for.</summary>
    public abstract string Path { get; }

    /// <summary>Rows of (schema): the ones worth offering.</summary>
    public abstract string Schemas { get; }

    /// <summary>
    /// Rows of (schema, name, kind, schema of the synonym's target, name of the target); relations before routines, so that a
    /// limit cuts the routines first. The names of the search path.
    /// </summary>
    public abstract string PathNames { get; }

    /// <summary>As <see cref="PathNames"/>, for every other schema that is not of the engine itself.</summary>
    public abstract string OtherNames { get; }

    /// <summary>Rows of (schema, package, member) for the packages of the search path; null when the engine has none.</summary>
    public virtual string? Members => null;

    /// <summary>As <see cref="PathNames"/>, for one schema.</summary>
    public (string Sql, IReadOnlyDictionary<string, object?> Parameters) SchemaNames(string schema) =>
        (OneSchemaNames, new Dictionary<string, object?> { [SchemaParameter] = schema });

    /// <summary>Rows of (schema, table, column, type), in the order of the table.</summary>
    public abstract string Columns(string tables);

    /// <summary>Rows of (schema, table, column) of the primary keys.</summary>
    public abstract string PrimaryKeys(string tables);

    /// <summary>Rows of (schema, table, constraint, column, referenced schema, referenced table, referenced column), in key order.</summary>
    public abstract string ForeignKeys(string tables);

    /// <summary>One row when the engine itself finds a table, view or synonym by that name, as an unqualified name is found.</summary>
    public abstract (string Sql, IReadOnlyDictionary<string, object?> Parameters) Exists(IReadOnlyList<string> parts);

    /// <summary>The three queries that describe some tables, and the parameters they share.</summary>
    public (string[] Sql, IReadOnlyDictionary<string, object?> Parameters) Shapes(IReadOnlyList<(string Schema, string Name)> tables)
    {
        var parameters = new Dictionary<string, object?>();
        for (var i = 0; i < tables.Count; i++)
        {
            parameters[$"doorman_s{i}"] = tables[i].Schema;
            parameters[$"doorman_t{i}"] = tables[i].Name;
        }

        return (
            [
                ForTables(Columns, ColumnsKey, tables.Count),
                ForTables(PrimaryKeys, PrimaryKeysKey, tables.Count),
                ForTables(ForeignKeys, ForeignKeysKey, tables.Count),
            ],
            parameters);
    }

    /// <summary>One query for the first <paramref name="count"/> tables of the parameters.</summary>
    protected virtual string ForTables(Func<string, string> query, (string Schema, string Table) key, int count)
    {
        var filter = new StringBuilder("(");
        for (var i = 0; i < count; i++)
        {
            filter.Append(i == 0 ? "" : " OR ").Append($"({OneTable(key, i)})");
        }

        return query(filter.Append(')').ToString());
    }

    protected string OneTable((string Schema, string Table) key, int index) =>
        $"{key.Schema} = {Prefix}doorman_s{index} AND {key.Table} = {Prefix}doorman_t{index}";

    protected virtual char Prefix => '@';

    protected abstract string OneSchemaNames { get; }

    protected abstract (string Schema, string Table) ColumnsKey { get; }

    protected abstract (string Schema, string Table) PrimaryKeysKey { get; }

    protected abstract (string Schema, string Table) ForeignKeysKey { get; }

    private sealed class Oracle : ConsoleCatalogQueries
    {
        private const string Names = """
            SELECT o.owner, o.object_name,
                   CASE o.object_type WHEN 'TABLE' THEN 'T' WHEN 'SYNONYM' THEN 'S' WHEN 'PROCEDURE' THEN 'P'
                        WHEN 'FUNCTION' THEN 'F' WHEN 'PACKAGE' THEN 'K' ELSE 'V' END,
                   CASE WHEN s.db_link IS NULL THEN s.table_owner END,
                   CASE WHEN s.db_link IS NULL THEN s.table_name END
            FROM all_objects o
            LEFT JOIN all_synonyms s ON o.object_type = 'SYNONYM' AND s.owner = o.owner AND s.synonym_name = o.object_name
            WHERE o.object_type IN ('TABLE', 'VIEW', 'SYNONYM', 'PROCEDURE', 'FUNCTION', 'PACKAGE')
              AND o.object_name NOT LIKE 'BIN$%'
              AND
            """;

        private const string Order = " ORDER BY CASE WHEN o.object_type IN ('TABLE', 'VIEW', 'SYNONYM') THEN 0 ELSE 1 END, o.owner, o.object_name";

        public override string Path => "SELECT SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') FROM dual";

        public override string Schemas => """
            SELECT u.username FROM all_users u
            WHERE u.oracle_maintained = 'N' OR u.username = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')
            ORDER BY u.username
            """;

        public override string PathNames => Names + " o.owner = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')" + Order;

        public override string OtherNames =>
            Names + " o.oracle_maintained = 'N' AND o.owner <> SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA')" + Order;

        public override string Members => """
            SELECT p.owner, p.object_name, p.procedure_name
            FROM all_procedures p
            WHERE p.owner = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') AND p.object_type = 'PACKAGE' AND p.procedure_name IS NOT NULL
            ORDER BY p.object_name, p.procedure_name
            """;

        protected override char Prefix => ':';

        protected override string OneSchemaNames => Names + " o.owner = :doorman_schema" + Order;

        protected override (string Schema, string Table) ColumnsKey => ("c.owner", "c.table_name");

        protected override (string Schema, string Table) PrimaryKeysKey => ("c.owner", "c.table_name");

        protected override (string Schema, string Table) ForeignKeysKey => ("c.owner", "c.table_name");

        public override string Columns(string tables) => $"""
            SELECT c.owner, c.table_name, c.column_name,
                   CASE WHEN c.data_type IN ('VARCHAR2', 'NVARCHAR2', 'CHAR', 'NCHAR') THEN c.data_type || '(' || c.char_length || ')'
                        WHEN c.data_type = 'RAW' THEN 'RAW(' || c.data_length || ')'
                        WHEN c.data_type = 'NUMBER' AND c.data_precision IS NOT NULL
                          THEN 'NUMBER(' || c.data_precision || CASE WHEN c.data_scale <> 0 THEN ',' || c.data_scale END || ')'
                        ELSE c.data_type END
            FROM all_tab_columns c
            WHERE {tables}
            ORDER BY c.owner, c.table_name, c.column_id
            """;

        public override string PrimaryKeys(string tables) => $"""
            SELECT c.owner, c.table_name, cc.column_name
            FROM all_constraints c
            JOIN all_cons_columns cc ON cc.owner = c.owner AND cc.constraint_name = c.constraint_name AND cc.table_name = c.table_name
            WHERE c.constraint_type = 'P' AND {tables}
            """;

        public override string ForeignKeys(string tables) => $"""
            SELECT c.owner, c.table_name, c.constraint_name, cc.column_name, r.owner, r.table_name, rc.column_name
            FROM all_constraints c
            JOIN all_cons_columns cc ON cc.owner = c.owner AND cc.constraint_name = c.constraint_name AND cc.table_name = c.table_name
            JOIN all_constraints r ON r.owner = c.r_owner AND r.constraint_name = c.r_constraint_name
            JOIN all_cons_columns rc ON rc.owner = r.owner AND rc.constraint_name = r.constraint_name AND rc.position = cc.position
            WHERE c.constraint_type = 'R' AND {tables}
            ORDER BY c.owner, c.table_name, c.constraint_name, cc.position
            """;

        public override (string Sql, IReadOnlyDictionary<string, object?> Parameters) Exists(IReadOnlyList<string> parts)
        {
            // Synonyms of PUBLIC count: that is how the dictionary views and DUAL are found.
            const string sql = """
                SELECT 1 FROM all_objects o
                WHERE o.object_name = :doorman_name
                  AND o.object_type IN ('TABLE', 'VIEW', 'MATERIALIZED VIEW', 'SYNONYM')
                  AND
                """;
            return parts.Count == 1
                ? (sql + " o.owner IN (SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA'), 'PUBLIC')",
                    new Dictionary<string, object?> { ["doorman_name"] = parts[0] })
                : (sql + " o.owner = :doorman_schema",
                    new Dictionary<string, object?> { ["doorman_name"] = parts[1], [SchemaParameter] = parts[0] });
        }
    }

    private sealed class SqlServer : ConsoleCatalogQueries
    {
        // An unqualified name is looked for in the user's default schema and then in dbo.
        private const string InPath = "(COALESCE(SCHEMA_NAME(), N'dbo'), N'dbo')";

        private const string Names = """
            SELECT s.name, o.name,
                   CASE WHEN o.type = 'U' THEN 'T' WHEN o.type = 'V' THEN 'V' WHEN o.type = 'SN' THEN 'S'
                        WHEN o.type IN ('P', 'PC') THEN 'P' WHEN o.type IN ('FN', 'FS') THEN 'F' ELSE 'X' END,
                   CASE WHEN PARSENAME(sn.base_object_name, 4) IS NULL AND COALESCE(PARSENAME(sn.base_object_name, 3), DB_NAME()) = DB_NAME()
                        THEN COALESCE(PARSENAME(sn.base_object_name, 2), SCHEMA_NAME()) END,
                   PARSENAME(sn.base_object_name, 1)
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT JOIN sys.synonyms sn ON sn.object_id = o.object_id
            WHERE o.type IN ('U', 'V', 'SN', 'P', 'PC', 'FN', 'FS', 'IF', 'TF', 'FT')
              AND
            """;

        private const string Order = " ORDER BY CASE WHEN o.type IN ('U', 'V', 'SN') THEN 0 ELSE 1 END, s.name, o.name";

        public override string Path =>
            "SELECT p.name FROM (SELECT COALESCE(SCHEMA_NAME(), N'dbo') AS name, 0 AS place UNION ALL SELECT N'dbo', 1) p ORDER BY p.place";

        // The schemas of the fixed roles (db_owner...) start at 16384.
        public override string Schemas =>
            "SELECT s.name FROM sys.schemas s WHERE s.schema_id < 16384 AND s.name NOT IN (N'sys', N'INFORMATION_SCHEMA', N'guest') ORDER BY s.name";

        public override string PathNames => Names + " s.name IN " + InPath + Order;

        public override string OtherNames => Names + " s.name NOT IN " + InPath + Order;

        protected override string OneSchemaNames => Names + " s.name = @doorman_schema" + Order;

        protected override (string Schema, string Table) ColumnsKey => ("s.name", "o.name");

        protected override (string Schema, string Table) PrimaryKeysKey => ("s.name", "o.name");

        protected override (string Schema, string Table) ForeignKeysKey => ("s.name", "o.name");

        public override string Columns(string tables) => $"""
            SELECT s.name, o.name, c.name,
                   t.name + CASE WHEN t.name IN ('varchar', 'char', 'varbinary', 'binary')
                                   THEN '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(c.max_length AS varchar(10)) END + ')'
                                 WHEN t.name IN ('nvarchar', 'nchar')
                                   THEN '(' + CASE WHEN c.max_length = -1 THEN 'max' ELSE CAST(c.max_length / 2 AS varchar(10)) END + ')'
                                 WHEN t.name IN ('decimal', 'numeric')
                                   THEN '(' + CAST(c.precision AS varchar(10)) + ',' + CAST(c.scale AS varchar(10)) + ')'
                                 ELSE '' END
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.columns c ON c.object_id = o.object_id
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE {tables}
            ORDER BY s.name, o.name, c.column_id
            """;

        public override string PrimaryKeys(string tables) => $"""
            SELECT s.name, o.name, c.name
            FROM sys.key_constraints k
            JOIN sys.objects o ON o.object_id = k.parent_object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.index_columns ic ON ic.object_id = k.parent_object_id AND ic.index_id = k.unique_index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE k.type = 'PK' AND {tables}
            """;

        public override string ForeignKeys(string tables) => $"""
            SELECT s.name, o.name, k.name, pc.name, SCHEMA_NAME(r.schema_id), r.name, rc.name
            FROM sys.foreign_keys k
            JOIN sys.objects o ON o.object_id = k.parent_object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.foreign_key_columns kc ON kc.constraint_object_id = k.object_id
            JOIN sys.columns pc ON pc.object_id = kc.parent_object_id AND pc.column_id = kc.parent_column_id
            JOIN sys.objects r ON r.object_id = kc.referenced_object_id
            JOIN sys.columns rc ON rc.object_id = kc.referenced_object_id AND rc.column_id = kc.referenced_column_id
            WHERE {tables}
            ORDER BY s.name, o.name, k.name, kc.constraint_column_id
            """;

        public override (string Sql, IReadOnlyDictionary<string, object?> Parameters) Exists(IReadOnlyList<string> parts) => (
            "SELECT 1 WHERE OBJECT_ID(@doorman_name) IS NOT NULL",
            new Dictionary<string, object?>
            {
                ["doorman_name"] = string.Join('.', parts.Select(part => "[" + part.Replace("]", "]]", StringComparison.Ordinal) + "]")),
            });
    }

    private sealed class PostgreSql : ConsoleCatalogQueries
    {
        private const string InPath = "n.nspname = ANY (pg_catalog.current_schemas(false))";

        private const string UserSchema = "n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'";

        public override string Path =>
            "SELECT p.name FROM pg_catalog.unnest(pg_catalog.current_schemas(false)) WITH ORDINALITY AS p (name, place) ORDER BY p.place";

        public override string Schemas => $"SELECT n.nspname FROM pg_catalog.pg_namespace n WHERE {UserSchema} ORDER BY n.nspname";

        public override string PathNames => Names(InPath);

        public override string OtherNames => Names($"{UserSchema} AND NOT ({InPath})");

        protected override string OneSchemaNames => Names("n.nspname = @doorman_schema");

        protected override (string Schema, string Table) ColumnsKey => ("n.nspname", "c.relname");

        protected override (string Schema, string Table) PrimaryKeysKey => ("n.nspname", "c.relname");

        protected override (string Schema, string Table) ForeignKeysKey => ("n.nspname", "c.relname");

        public override string Columns(string tables) => $"""
            SELECT n.nspname, c.relname, a.attname, pg_catalog.format_type(a.atttypid, a.atttypmod)
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE {tables}
            ORDER BY n.nspname, c.relname, a.attnum
            """;

        public override string PrimaryKeys(string tables) => $"""
            SELECT n.nspname, c.relname, a.attname
            FROM pg_catalog.pg_constraint k
            JOIN pg_catalog.pg_class c ON c.oid = k.conrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum = ANY (k.conkey)
            WHERE k.contype = 'p' AND {tables}
            """;

        public override string ForeignKeys(string tables) => $"""
            SELECT n.nspname, c.relname, k.conname, a.attname, rn.nspname, r.relname, ra.attname
            FROM pg_catalog.pg_constraint k
            JOIN pg_catalog.pg_class c ON c.oid = k.conrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_class r ON r.oid = k.confrelid
            JOIN pg_catalog.pg_namespace rn ON rn.oid = r.relnamespace
            CROSS JOIN LATERAL pg_catalog.generate_subscripts(k.conkey, 1) AS i (place)
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum = k.conkey[i.place]
            JOIN pg_catalog.pg_attribute ra ON ra.attrelid = r.oid AND ra.attnum = k.confkey[i.place]
            WHERE k.contype = 'f' AND {tables}
            ORDER BY n.nspname, c.relname, k.conname, i.place
            """;

        public override (string Sql, IReadOnlyDictionary<string, object?> Parameters) Exists(IReadOnlyList<string> parts) => (
            "SELECT 1 WHERE pg_catalog.to_regclass(@doorman_name) IS NOT NULL",
            new Dictionary<string, object?>
            {
                ["doorman_name"] = string.Join('.', parts.Select(part => "\"" + part.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")),
            });

        private static string Names(string schemas) => $"""
            SELECT x.nspname, x.name, x.kind, NULL, NULL
            FROM (SELECT n.nspname, c.relname AS name, CASE WHEN c.relkind IN ('v', 'm') THEN 'V' ELSE 'T' END AS kind, 0 AS place
                  FROM pg_catalog.pg_class c
                  JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                  WHERE c.relkind IN ('r', 'p', 'f', 'v', 'm') AND {schemas}
                  UNION ALL
                  SELECT DISTINCT n.nspname, p.proname, CASE WHEN p.prokind = 'p' THEN 'P' WHEN p.proretset THEN 'X' ELSE 'F' END, 1
                  FROM pg_catalog.pg_proc p
                  JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
                  WHERE p.prokind IN ('p', 'f') AND {schemas}) x
            ORDER BY x.place, x.nspname, x.name
            """;
    }

    /// <summary>
    /// MySQL and MariaDB: a schema is a database, and an unqualified name is only looked for in the current one. The names are
    /// compared by the server, with case or without it as it is configured (lower_case_table_names).
    /// </summary>
    private sealed class MySql : ConsoleCatalogQueries
    {
        private const string NotSystem = "NOT IN ('information_schema', 'mysql', 'performance_schema', 'sys')";

        // No row when the connection has no database: then nothing can be said about an unqualified name.
        public override string Path => "SELECT s.SCHEMA_NAME FROM information_schema.SCHEMATA s WHERE s.SCHEMA_NAME = DATABASE()";

        public override string Schemas =>
            $"SELECT s.SCHEMA_NAME FROM information_schema.SCHEMATA s WHERE s.SCHEMA_NAME {NotSystem} ORDER BY s.SCHEMA_NAME";

        public override string PathNames => Names("{0} = DATABASE()");

        public override string OtherNames => Names($"{{0}} {NotSystem} AND NOT ({{0}} <=> DATABASE())");

        protected override string OneSchemaNames => Names("{0} = @doorman_schema");

        protected override (string Schema, string Table) ColumnsKey => ("c.TABLE_SCHEMA", "c.TABLE_NAME");

        protected override (string Schema, string Table) PrimaryKeysKey => ("s.TABLE_SCHEMA", "s.TABLE_NAME");

        protected override (string Schema, string Table) ForeignKeysKey => ("k.TABLE_SCHEMA", "k.TABLE_NAME");

        /// <summary>
        /// One query per table, joined: MariaDB and older MySQL versions build information_schema by opening every table of the
        /// server, unless the query says one database and one table, which an OR does not. Each one brings its order as place.
        /// </summary>
        protected override string ForTables(Func<string, string> query, (string Schema, string Table) key, int count) =>
            string.Join("\nUNION ALL\n", Enumerable.Range(0, count).Select(i => query(OneTable(key, i)))) + "\nORDER BY place";

        // The type of an ENUM or SET lists its values: only its name is read.
        public override string Columns(string tables) => $"""
            SELECT c.TABLE_SCHEMA, c.TABLE_NAME, c.COLUMN_NAME,
                   CASE WHEN c.DATA_TYPE IN ('enum', 'set') THEN CAST(c.DATA_TYPE AS CHAR) ELSE CAST(c.COLUMN_TYPE AS CHAR) END,
                   c.ORDINAL_POSITION AS place
            FROM information_schema.COLUMNS c
            WHERE {tables}
            """;

        public override string PrimaryKeys(string tables) => $"""
            SELECT s.TABLE_SCHEMA, s.TABLE_NAME, s.COLUMN_NAME, s.SEQ_IN_INDEX AS place
            FROM information_schema.STATISTICS s
            WHERE s.INDEX_NAME = 'PRIMARY' AND {tables}
            """;

        public override string ForeignKeys(string tables) => $"""
            SELECT k.TABLE_SCHEMA, k.TABLE_NAME, k.CONSTRAINT_NAME, k.COLUMN_NAME,
                   k.REFERENCED_TABLE_SCHEMA, k.REFERENCED_TABLE_NAME, k.REFERENCED_COLUMN_NAME, k.ORDINAL_POSITION AS place
            FROM information_schema.KEY_COLUMN_USAGE k
            WHERE k.REFERENCED_TABLE_NAME IS NOT NULL AND {tables}
            """;

        public override (string Sql, IReadOnlyDictionary<string, object?> Parameters) Exists(IReadOnlyList<string> parts)
        {
            const string sql = "SELECT 1 FROM information_schema.TABLES t WHERE t.TABLE_NAME = @doorman_name AND t.TABLE_SCHEMA = ";
            return parts.Count == 1
                ? (sql + "DATABASE()", new Dictionary<string, object?> { ["doorman_name"] = parts[0] })
                : (sql + "@doorman_schema",
                    new Dictionary<string, object?> { ["doorman_name"] = parts[1], [SchemaParameter] = parts[0] });
        }

        // CAST: the lists of tables and routines may compare names in different ways, which UNION refuses.
        private static string Names(string filter) => $"""
            SELECT x.owner_name, x.object_name, x.kind, NULL, NULL
            FROM (SELECT CAST(t.TABLE_SCHEMA AS CHAR) AS owner_name, CAST(t.TABLE_NAME AS CHAR) AS object_name,
                         CASE WHEN t.TABLE_TYPE LIKE '%VIEW%' THEN 'V' ELSE 'T' END AS kind, 0 AS place
                  FROM information_schema.TABLES t
                  WHERE {filter.Replace("{0}", "t.TABLE_SCHEMA", StringComparison.Ordinal)}
                  UNION ALL
                  SELECT CAST(r.ROUTINE_SCHEMA AS CHAR), CAST(r.ROUTINE_NAME AS CHAR),
                         CASE WHEN r.ROUTINE_TYPE = 'PROCEDURE' THEN 'P' ELSE 'F' END, 1
                  FROM information_schema.ROUTINES r
                  WHERE r.ROUTINE_TYPE IN ('PROCEDURE', 'FUNCTION') AND {filter.Replace("{0}", "r.ROUTINE_SCHEMA", StringComparison.Ordinal)}) x
            ORDER BY x.place, x.owner_name, x.object_name
            """;
    }
}

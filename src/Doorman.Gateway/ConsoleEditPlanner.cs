namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>
/// Decides which columns of a single-table result set the grid may edit, from the select list, the table's description
/// (columns, primary key), its identity and computed flags and the result's masked columns. Pure: no database.
/// </summary>
public static class ConsoleEditPlanner
{
    /// <summary>
    /// The plan for <paramref name="result"/>. The select list is lined up with the result by position (<c>*</c> expands to
    /// the table's columns in order); only bare columns whose result name matches map to table columns, everything else is
    /// an expression. Editable only when every primary key column is mapped, not masked and of a type matched exactly.
    /// </summary>
    public static ConsoleEditPlan Plan(
        Guid connectionId,
        DatabaseKind kind,
        ConsoleEditSource source,
        TableDescription table,
        IReadOnlyDictionary<string, ConsoleColumnFlags> flags,
        QueryResult result)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(flags);
        ArgumentNullException.ThrowIfNull(result);

        var described = new ConsoleEditPlan { ConnectionId = connectionId, Kind = kind, Schema = table.Schema, Table = table.Name };

        // Line up the select list with the result columns.
        var mapped = new List<ColumnDescription?>();
        foreach (var item in source.Items)
        {
            if (item.IsStar)
            {
                mapped.AddRange(table.Columns);
            }
            else
            {
                mapped.Add(item.Column is { } name ? Find(table.Columns, name, item.Quoted, kind) : null);
            }
        }

        if (mapped.Count != result.Columns.Count)
        {
            return described with { Refusal = ConsoleEditRefusal.ColumnsMismatch };
        }

        // A plain column keeps its own name (or the alias written for it); anything else is not trusted.
        var aliases = ExpandAliases(source, table);
        for (var i = 0; i < mapped.Count; i++)
        {
            if (mapped[i] is { } column)
            {
                var expected = aliases[i] ?? column.Name;
                if (!string.Equals(expected, result.Columns[i].Name, StringComparison.OrdinalIgnoreCase))
                {
                    mapped[i] = null;
                }
            }
        }

        var masked = new HashSet<string>(result.MaskedColumns, StringComparer.OrdinalIgnoreCase);
        var key = new HashSet<string>(table.PrimaryKey, StringComparer.Ordinal);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var column in mapped.OfType<ColumnDescription>())
        {
            seen[column.Name] = seen.GetValueOrDefault(column.Name) + 1;
        }

        var columns = new List<ConsoleEditColumn>(mapped.Count);
        for (var i = 0; i < mapped.Count; i++)
        {
            var name = result.Columns[i].Name;
            if (mapped[i] is not { } column)
            {
                columns.Add(new ConsoleEditColumn(i, name, null, result.Columns[i].DataType, ConsoleValueKind.Other, ConsoleColumnLock.Expression, false, false, null));
                continue;
            }

            var (valueKind, typeLock) = ConsoleEditTypes.Classify(kind, column);
            var flag = flags.GetValueOrDefault(column.Name);
            var rowVersion = typeLock == ConsoleColumnLock.RowVersion;
            var generated = rowVersion || flag?.IsIdentity == true || flag?.IsComputed == true;
            var lockReason = typeLock != ConsoleColumnLock.None ? typeLock
                : flag?.IsComputed == true ? ConsoleColumnLock.Computed
                : flag?.IsIdentity == true ? ConsoleColumnLock.Identity
                : seen[column.Name] > 1 ? ConsoleColumnLock.Duplicate
                : masked.Contains(name) ? ConsoleColumnLock.Masked
                : ConsoleColumnLock.None;
            var cast = kind == DatabaseKind.PostgreSql && valueKind == ConsoleValueKind.Other ? column.DataType : null;
            columns.Add(new ConsoleEditColumn(i, name, column.Name, column.DataType, valueKind, lockReason, key.Contains(column.Name), generated, cast));
        }

        described = described with { Columns = columns };
        if (string.Equals(table.Type, "VIEW", StringComparison.OrdinalIgnoreCase))
        {
            return described with { Refusal = ConsoleEditRefusal.View };
        }

        if (table.PrimaryKey.Count == 0)
        {
            return described with { Refusal = ConsoleEditRefusal.NoPrimaryKey };
        }

        var keyIndexes = new List<int>(table.PrimaryKey.Count);
        foreach (var keyColumn in table.PrimaryKey)
        {
            var found = columns.FirstOrDefault(column => column.BaseName == keyColumn);
            if (found is null)
            {
                return described with { Refusal = ConsoleEditRefusal.KeyNotInResult, RefusalColumn = keyColumn };
            }

            if (masked.Contains(found.Name))
            {
                return described with { Refusal = ConsoleEditRefusal.KeyMasked, RefusalColumn = found.Name };
            }

            if (!IsExactKeyType(found))
            {
                return described with { Refusal = ConsoleEditRefusal.KeyType, RefusalColumn = found.Name };
            }

            keyIndexes.Add(found.Index);
        }

        return described with { Key = keyIndexes };
    }

    /// <summary>Key values are matched with "=": they must come back from the reader exactly as stored.</summary>
    private static bool IsExactKeyType(ConsoleEditColumn column) =>
        column.ValueKind != ConsoleValueKind.Float
        && column.Lock is ConsoleColumnLock.None or ConsoleColumnLock.Identity or ConsoleColumnLock.Duplicate or ConsoleColumnLock.Computed;

    /// <summary>The alias of each result position (null for none or for columns expanded from <c>*</c>).</summary>
    private static List<string?> ExpandAliases(ConsoleEditSource source, TableDescription table)
    {
        var aliases = new List<string?>();
        foreach (var item in source.Items)
        {
            if (item.IsStar)
            {
                aliases.AddRange(Enumerable.Repeat<string?>(null, table.Columns.Count));
            }
            else
            {
                aliases.Add(item.Alias);
            }
        }

        return aliases;
    }

    /// <summary>
    /// The table column a select-list name refers to: a quoted name as written; an unquoted one folded like the server does
    /// (Oracle upper case, PostgreSQL lower case) or without case (SQL Server, and MySQL even when quoted).
    /// </summary>
    private static ColumnDescription? Find(IReadOnlyList<ColumnDescription> columns, string name, bool quoted, DatabaseKind kind)
    {
        if (quoted && kind != DatabaseKind.MySql)
        {
            return columns.FirstOrDefault(column => string.Equals(column.Name, name, StringComparison.Ordinal));
        }

        return kind switch
        {
            DatabaseKind.Oracle => columns.FirstOrDefault(column => string.Equals(column.Name, name.ToUpperInvariant(), StringComparison.Ordinal)),
            DatabaseKind.PostgreSql => columns.FirstOrDefault(column => string.Equals(column.Name, FoldLower(name), StringComparison.Ordinal)),
            _ => columns.Where(column => string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [var single]
                ? single
                : null,
        };
    }

    /// <summary>PostgreSQL folds unquoted names to lower case, ASCII letters only.</summary>
    private static string FoldLower(string name) =>
        string.Create(name.Length, name, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = char.IsAsciiLetterUpper(source[i]) ? (char)(source[i] + 32) : source[i];
            }
        });
}

/// <summary>How each engine's column types are edited in the grid.</summary>
public static class ConsoleEditTypes
{
    /// <summary>The value kind of a described column, and the lock its type imposes (LOB, binary, row version, unsupported).</summary>
    public static (ConsoleValueKind Kind, ConsoleColumnLock Lock) Classify(DatabaseKind kind, ColumnDescription column)
    {
        ArgumentNullException.ThrowIfNull(column);
        var type = column.DataType.Trim().ToLowerInvariant();
        return kind switch
        {
            DatabaseKind.SqlServer => SqlServer(type, column.Length),
            DatabaseKind.Oracle => Oracle(type, column.Scale),
            DatabaseKind.PostgreSql => PostgreSql(type),
            DatabaseKind.MySql => MySql(type),
            _ => (ConsoleValueKind.Other, ConsoleColumnLock.UnsupportedType),
        };
    }

    private static (ConsoleValueKind, ConsoleColumnLock) SqlServer(string type, int? length)
    {
        var max = length == -1;
        return type switch
        {
            "char" or "nchar" or "varchar" or "nvarchar" => max ? (ConsoleValueKind.Text, ConsoleColumnLock.Lob) : (ConsoleValueKind.Text, ConsoleColumnLock.None),
            "text" or "ntext" or "xml" => (ConsoleValueKind.Text, ConsoleColumnLock.Lob),
            "binary" or "varbinary" or "image" => (ConsoleValueKind.Other, max || type == "image" ? ConsoleColumnLock.Lob : ConsoleColumnLock.Binary),
            "timestamp" or "rowversion" => (ConsoleValueKind.Other, ConsoleColumnLock.RowVersion),
            "bigint" or "int" or "smallint" or "tinyint" => (ConsoleValueKind.Integer, ConsoleColumnLock.None),
            "decimal" or "numeric" or "money" or "smallmoney" => (ConsoleValueKind.Decimal, ConsoleColumnLock.None),
            "float" or "real" => (ConsoleValueKind.Float, ConsoleColumnLock.None),
            "bit" => (ConsoleValueKind.Boolean, ConsoleColumnLock.None),
            "date" => (ConsoleValueKind.Date, ConsoleColumnLock.None),
            "datetime" or "datetime2" or "smalldatetime" => (ConsoleValueKind.DateTime, ConsoleColumnLock.None),
            "datetimeoffset" => (ConsoleValueKind.DateTimeOffset, ConsoleColumnLock.None),
            "time" => (ConsoleValueKind.Time, ConsoleColumnLock.None),
            "uniqueidentifier" => (ConsoleValueKind.Other, ConsoleColumnLock.None),
            _ => (ConsoleValueKind.Other, ConsoleColumnLock.UnsupportedType),
        };
    }

    private static (ConsoleValueKind, ConsoleColumnLock) Oracle(string type, int? scale)
    {
        if (type.StartsWith("timestamp", StringComparison.Ordinal))
        {
            // TIMESTAMP(n) is read as a date and time; with a time zone it comes back as text.
            return type.Contains("time zone", StringComparison.Ordinal)
                ? (ConsoleValueKind.Other, ConsoleColumnLock.UnsupportedType)
                : (ConsoleValueKind.DateTime, ConsoleColumnLock.None);
        }

        return type switch
        {
            "varchar2" or "nvarchar2" or "char" or "nchar" or "varchar" => (ConsoleValueKind.Text, ConsoleColumnLock.None),
            "clob" or "nclob" or "long" => (ConsoleValueKind.Text, ConsoleColumnLock.Lob),
            "blob" or "bfile" or "long raw" => (ConsoleValueKind.Other, ConsoleColumnLock.Lob),
            "raw" => (ConsoleValueKind.Other, ConsoleColumnLock.Binary),
            "number" or "integer" => scale == 0 ? (ConsoleValueKind.Integer, ConsoleColumnLock.None) : (ConsoleValueKind.Decimal, ConsoleColumnLock.None),
            "float" => (ConsoleValueKind.Decimal, ConsoleColumnLock.None),
            "binary_float" or "binary_double" => (ConsoleValueKind.Float, ConsoleColumnLock.None),
            "date" => (ConsoleValueKind.DateTime, ConsoleColumnLock.None),
            _ => (ConsoleValueKind.Other, ConsoleColumnLock.UnsupportedType),
        };
    }

    private static (ConsoleValueKind, ConsoleColumnLock) PostgreSql(string type)
    {
        // format_type(): "character varying(50)", "numeric(10,2)", "timestamp(3) without time zone", "integer[]".
        if (type.EndsWith("[]", StringComparison.Ordinal))
        {
            return (ConsoleValueKind.Other, ConsoleColumnLock.None);
        }

        var plain = StripModifier(type);
        return plain switch
        {
            "text" or "character varying" or "character" or "varchar" or "char" or "citext" or "name" or "\"char\"" => (ConsoleValueKind.Text, ConsoleColumnLock.None),
            "bytea" => (ConsoleValueKind.Other, ConsoleColumnLock.Binary),
            "smallint" or "integer" or "bigint" => (ConsoleValueKind.Integer, ConsoleColumnLock.None),
            "numeric" or "decimal" => (ConsoleValueKind.Decimal, ConsoleColumnLock.None),
            "real" or "double precision" => (ConsoleValueKind.Float, ConsoleColumnLock.None),
            "boolean" => (ConsoleValueKind.Boolean, ConsoleColumnLock.None),
            "date" => (ConsoleValueKind.Date, ConsoleColumnLock.None),
            "timestamp without time zone" or "timestamp" => (ConsoleValueKind.DateTime, ConsoleColumnLock.None),
            "timestamp with time zone" => (ConsoleValueKind.DateTimeUtc, ConsoleColumnLock.None),
            "time without time zone" or "time" => (ConsoleValueKind.Time, ConsoleColumnLock.None),

            // Read in a locale-dependent text form, or as an object the grid cannot hold.
            "money" or "tsvector" or "tsquery" or "point" or "line" or "lseg" or "box" or "path" or "polygon" or "circle"
                or "oid" or "regclass" or "xid" or "pg_lsn" => (ConsoleValueKind.Other, ConsoleColumnLock.UnsupportedType),
            _ => (ConsoleValueKind.Other, ConsoleColumnLock.None),
        };
    }

    private static (ConsoleValueKind, ConsoleColumnLock) MySql(string type)
    {
        // COLUMN_TYPE: "varchar(50)", "int unsigned", "decimal(10,2) unsigned zerofill", "enum('a','b')".
        var end = type.AsSpan().IndexOfAny('(', ' ');
        return (end < 0 ? type : type[..end]) switch
        {
            "char" or "varchar" or "tinytext" or "enum" or "set" => (ConsoleValueKind.Text, ConsoleColumnLock.None),
            "text" or "mediumtext" or "longtext" => (ConsoleValueKind.Text, ConsoleColumnLock.Lob),
            "tinyblob" or "blob" or "mediumblob" or "longblob" => (ConsoleValueKind.Other, ConsoleColumnLock.Lob),
            "binary" or "varbinary" => (ConsoleValueKind.Other, ConsoleColumnLock.Binary),
            "tinyint" or "smallint" or "mediumint" or "int" or "bigint" or "year" or "bit" => (ConsoleValueKind.Integer, ConsoleColumnLock.None),
            "decimal" => (ConsoleValueKind.Decimal, ConsoleColumnLock.None),
            "float" or "double" => (ConsoleValueKind.Float, ConsoleColumnLock.None),
            "date" => (ConsoleValueKind.Date, ConsoleColumnLock.None),
            "datetime" or "timestamp" => (ConsoleValueKind.DateTime, ConsoleColumnLock.None),
            "time" => (ConsoleValueKind.Time, ConsoleColumnLock.None),
            "json" or "uuid" or "inet4" or "inet6" => (ConsoleValueKind.Other, ConsoleColumnLock.None),
            _ => (ConsoleValueKind.Other, ConsoleColumnLock.UnsupportedType),
        };
    }

    /// <summary>"character varying(50)" → "character varying"; "timestamp(3) without time zone" → "timestamp without time zone".</summary>
    private static string StripModifier(string type)
    {
        var open = type.IndexOf('(', StringComparison.Ordinal);
        if (open < 0)
        {
            return type;
        }

        var close = type.IndexOf(')', open);
        return close < 0 ? type : (type[..open] + type[(close + 1)..]).Trim();
    }
}

namespace Doorman.Gateway;

using System.Globalization;
using System.Text;
using Doorman.Core;

/// <summary>
/// Turns the grid's pending changes into SQL: <c>DELETE FROM t WHERE k = :p1</c>, <c>UPDATE t SET c = :p2 WHERE k = :p3</c>,
/// <c>INSERT INTO t (c) VALUES (:p4)</c>. Names are quoted for the dialect (Oracle and PostgreSQL <c>"x"</c>, SQL Server
/// <c>[x]</c>, MySQL <c>`x`</c>) with their stored spelling; every value, key included, is a bound parameter (<c>:p1</c> in Oracle, <c>@p1</c>
/// elsewhere; PostgreSQL turns them into $n, MySQL into ?), never text in the SQL. Key values come from the result set the app holds.
/// Also writes "Copiar como INSERT" (literal values, for the clipboard).
/// </summary>
public static class ConsoleEditSql
{
    /// <summary>Longest text the grid accepts for one value.</summary>
    public const int MaxValueLength = 8_000;

    /// <summary>Validates <paramref name="changes"/> against the plan and the result set and builds the statements.</summary>
    public static ConsoleEditBuild Build(
        ConsoleEditPlan plan, QueryResult data, IReadOnlyList<ConsoleRowChange> changes, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(culture);

        var errors = new List<ConsoleEditError>();
        if (!plan.CanEdit || plan.Table is null)
        {
            errors.Add(new ConsoleEditError(0, -1, ConsoleEditErrorKind.NotEditable));
            return new ConsoleEditBuild(null, errors);
        }

        // Each change becomes at most one statement; values are typed before anything is written.
        var typed = new List<(int Change, ConsoleRowChange Row, List<(ConsoleEditColumn Column, object? Value)> Cells)>();
        var touched = new HashSet<int>();
        for (var c = 0; c < changes.Count; c++)
        {
            var change = changes[c];
            if (change.Kind != ConsoleChangeKind.Insert)
            {
                if (change.Row < 0 || change.Row >= data.Rows.Count)
                {
                    errors.Add(new ConsoleEditError(c, -1, ConsoleEditErrorKind.RowNotFound));
                    continue;
                }

                if (!touched.Add(change.Row))
                {
                    errors.Add(new ConsoleEditError(c, -1, ConsoleEditErrorKind.DuplicateChange));
                    continue;
                }

                if (plan.Key.Any(index => !IsUsableKey(data.Rows[change.Row], index)))
                {
                    errors.Add(new ConsoleEditError(c, -1, ConsoleEditErrorKind.LongValue));
                    continue;
                }
            }

            var cells = new List<(ConsoleEditColumn, object?)>();
            if (change.Kind != ConsoleChangeKind.Delete)
            {
                var latest = new Dictionary<int, string?>();
                foreach (var cell in change.Cells)
                {
                    latest[cell.Column] = cell.Text;
                }

                foreach (var (index, text) in latest.OrderBy(pair => pair.Key))
                {
                    if (index < 0 || index >= plan.Columns.Count || !plan.Columns[index].IsEditable)
                    {
                        errors.Add(new ConsoleEditError(c, index, ConsoleEditErrorKind.NotEditable));
                        continue;
                    }

                    var column = plan.Columns[index];
                    if (change.Kind == ConsoleChangeKind.Update && IsCutOnScreen(data.Rows[change.Row], index, culture))
                    {
                        errors.Add(new ConsoleEditError(c, index, ConsoleEditErrorKind.LongValue));
                        continue;
                    }

                    if (text is { Length: > MaxValueLength })
                    {
                        errors.Add(new ConsoleEditError(c, index, ConsoleEditErrorKind.LongValue));
                        continue;
                    }

                    if (!ConsoleEditValues.TryParse(text, column.ValueKind, culture, out var value, out var problem))
                    {
                        errors.Add(new ConsoleEditError(c, index, problem));
                        continue;
                    }

                    cells.Add((column, value));
                }

                if (change.Kind == ConsoleChangeKind.Insert && latest.Count == 0)
                {
                    errors.Add(new ConsoleEditError(c, -1, ConsoleEditErrorKind.EmptyInsert));
                    continue;
                }
            }

            if (change.Kind == ConsoleChangeKind.Update && change.Cells.Count == 0)
            {
                continue;
            }

            typed.Add((c, change, cells));
        }

        if (errors.Count > 0)
        {
            return new ConsoleEditBuild(null, errors);
        }

        var writer = new BatchWriter(plan);
        foreach (var (change, row, _) in typed.Where(entry => entry.Row.Kind == ConsoleChangeKind.Delete))
        {
            writer.Delete(change, data.Rows[row.Row]);
        }

        foreach (var (change, row, cells) in typed.Where(entry => entry.Row.Kind == ConsoleChangeKind.Update))
        {
            writer.Update(change, data.Rows[row.Row], cells);
        }

        foreach (var (change, _, cells) in typed.Where(entry => entry.Row.Kind == ConsoleChangeKind.Insert))
        {
            writer.Insert(change, cells);
        }

        return new ConsoleEditBuild(writer.Finish(), []);
    }

    /// <summary>
    /// "Copiar como INSERT": one INSERT per row in [<paramref name="from"/>, <paramref name="to"/>], with literal values in the
    /// dialect's syntax. Only the result's plain table columns, once each; never identity, computed, row version, LOB, binary
    /// or masked columns (their values on screen are not the stored ones), and a text the reader cut is left out of its row.
    /// Empty when the plan has no table.
    /// </summary>
    public static string CopyAsInsert(ConsoleEditPlan plan, QueryResult data, int from, int to)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(data);
        if (!plan.CanCopyInsert || data.Rows.Count == 0)
        {
            return string.Empty;
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        var columns = plan.Columns
            .Where(column => column.BaseName is not null && !column.Generated
                && column.Lock is ConsoleColumnLock.None or ConsoleColumnLock.Duplicate
                && used.Add(column.BaseName))
            .ToArray();
        if (columns.Length == 0)
        {
            return string.Empty;
        }

        var table = TableName(plan.Kind, plan.Schema, plan.Table!);
        var text = new StringBuilder();
        from = Math.Clamp(from, 0, data.Rows.Count - 1);
        to = Math.Clamp(to, from, data.Rows.Count - 1);
        for (var r = from; r <= to; r++)
        {
            var row = data.Rows[r];
            var present = columns.Where(column => !IsReaderCut(column.Index < row.Length ? row[column.Index] : null)).ToArray();
            if (present.Length == 0)
            {
                continue;
            }

            text.Append("INSERT INTO ").Append(table).Append(" (")
                .AppendJoin(", ", present.Select(column => Quote(plan.Kind, column.BaseName!)))
                .Append(") VALUES (")
                .AppendJoin(", ", present.Select(column => Literal(plan.Kind, column, column.Index < row.Length ? row[column.Index] : null)))
                .Append(");\r\n");
        }

        return text.ToString();
    }

    /// <summary>An identifier quoted for the dialect, with the quote character doubled inside.</summary>
    public static string Quote(DatabaseKind kind, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return kind switch
        {
            DatabaseKind.SqlServer => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]",
            DatabaseKind.MySql => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`",
            _ => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
        };
    }

    /// <summary>SCHEMA.TABLE, both quoted.</summary>
    public static string TableName(DatabaseKind kind, string? schema, string table) =>
        string.IsNullOrEmpty(schema) ? Quote(kind, table) : Quote(kind, schema) + "." + Quote(kind, table);

    /// <summary>A key value that can be matched: not cut by the reader (text over the reader's limit, binary placeholder).</summary>
    private static bool IsUsableKey(object?[] row, int index) =>
        index < row.Length && row[index] is not null && !IsReaderCut(row[index]);

    /// <summary>Text the provider's reader cut (over 4,000 characters, ending in "…").</summary>
    private static bool IsReaderCut(object? value) => value is string { Length: > 4_000 } text && text.EndsWith('…');

    /// <summary>The grid shows this value cut, or on one line: editing it there would start from a different text.</summary>
    private static bool IsCutOnScreen(object?[] row, int index, CultureInfo culture)
    {
        var shown = index < row.Length ? ConsoleExport.Display(row[index], culture) : null;
        return shown is not null && (shown.Length > ConsoleBridge.MaxCellDisplay || shown.AsSpan().IndexOfAny('\r', '\n', '\t') >= 0);
    }

    private static string Literal(DatabaseKind kind, ConsoleEditColumn column, object? value) => value switch
    {
        null => "NULL",
        bool flag => kind == DatabaseKind.PostgreSql ? (flag ? "TRUE" : "FALSE") : (flag ? "1" : "0"),
        long or int or short or byte or decimal => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        DateTime moment => DateLiteral(kind, column.ValueKind, moment),
        DateTimeOffset moment => Prefixed(kind, "TIMESTAMP", moment.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture)),
        TimeSpan span when kind == DatabaseKind.MySql => MySqlTime(span),
        TimeSpan span => "'" + span.ToString("c", CultureInfo.InvariantCulture) + "'",
        _ => Text(kind, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty),
    };

    private static string DateLiteral(DatabaseKind kind, ConsoleValueKind valueKind, DateTime moment)
    {
        if (valueKind == ConsoleValueKind.Date)
        {
            var date = moment.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return kind == DatabaseKind.SqlServer ? "'" + date + "'" : "DATE '" + date + "'";
        }

        var text = moment.ToString(moment.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
        if (kind == DatabaseKind.MySql && text.Length > 26)
        {
            text = text[..26]; // six digits at most
        }

        if (valueKind == ConsoleValueKind.DateTimeUtc)
        {
            text += "+00";
        }

        return Prefixed(kind, "TIMESTAMP", text);
    }

    /// <summary>A MySQL TIME, which goes up to 838 hours: '-26:03:04.5'.</summary>
    private static string MySqlTime(TimeSpan span)
    {
        var absolute = span.Duration();
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"{(span < TimeSpan.Zero ? "-" : string.Empty)}{(int)absolute.TotalHours:00}:{absolute.Minutes:00}:{absolute.Seconds:00}");
        var micro = absolute.Ticks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond;
        return "'" + (micro == 0 ? text : text + "." + micro.ToString("000000", CultureInfo.InvariantCulture)) + "'";
    }

    /// <summary>A typed literal in Oracle, PostgreSQL and MySQL (TIMESTAMP '...'); SQL Server converts the ISO text itself.</summary>
    private static string Prefixed(DatabaseKind kind, string type, string text) =>
        kind == DatabaseKind.SqlServer ? "'" + text.Replace(' ', 'T') + "'" : type + " '" + text + "'";

    private static string Text(DatabaseKind kind, string text) =>
        (kind == DatabaseKind.SqlServer ? "N'" : "'")
        + (kind == DatabaseKind.MySql ? text.Replace("\\", "\\\\", StringComparison.Ordinal) : text).Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>Writes the statements of one batch with globally unique parameter names (p1, p2...).</summary>
    private sealed class BatchWriter(ConsoleEditPlan plan)
    {
        private readonly List<SqlStatement> _statements = [];
        private readonly Dictionary<string, object?> _parameters = new(StringComparer.Ordinal);
        private readonly List<int> _changes = [];
        private readonly string _table = TableName(plan.Kind, plan.Schema, plan.Table!);
        private int _updates;
        private int _inserts;
        private int _deletes;

        public void Delete(int change, object?[] row)
        {
            Add(change, StatementKind.Delete, "DELETE FROM " + _table + Where(row));
            _deletes++;
        }

        public void Update(int change, object?[] row, List<(ConsoleEditColumn Column, object? Value)> cells)
        {
            var set = string.Join(", ", cells.Select(cell => Quote(plan.Kind, cell.Column.BaseName!) + " = " + Bind(cell.Column, cell.Value)));
            Add(change, StatementKind.Update, "UPDATE " + _table + " SET " + set + Where(row));
            _updates++;
        }

        public void Insert(int change, List<(ConsoleEditColumn Column, object? Value)> cells)
        {
            var names = string.Join(", ", cells.Select(cell => Quote(plan.Kind, cell.Column.BaseName!)));
            var values = string.Join(", ", cells.Select(cell => Bind(cell.Column, cell.Value)));
            Add(change, StatementKind.Insert, "INSERT INTO " + _table + " (" + names + ") VALUES (" + values + ")");
            _inserts++;
        }

        public ConsoleEditBatch Finish() => new()
        {
            Sql = string.Join(";\n", _statements.Select(statement => statement.Text)) + (_statements.Count > 0 ? ";" : string.Empty),
            Statements = _statements,
            Parameters = _parameters,
            Changes = _changes,
            Updates = _updates,
            Inserts = _inserts,
            Deletes = _deletes,
        };

        private string Where(object?[] row) =>
            " WHERE " + string.Join(" AND ", plan.Key.Select(index =>
            {
                var column = plan.Columns[index];
                return Quote(plan.Kind, column.BaseName!) + " = " + Bind(column, row[index]);
            }));

        private string Bind(ConsoleEditColumn column, object? value)
        {
            var name = "p" + (_parameters.Count + 1).ToString(CultureInfo.InvariantCulture);
            _parameters[name] = value;
            var placeholder = (plan.Kind == DatabaseKind.Oracle ? ":" : "@") + name;
            return column.CastType is { } type && value is not null ? "CAST(" + placeholder + " AS " + type + ")" : placeholder;
        }

        private void Add(int change, StatementKind kind, string text)
        {
            _statements.Add(new SqlStatement { Text = text, Kind = kind, ReferencedObjects = [_table] });
            _changes.Add(change);
        }
    }
}

/// <summary>Reads the values typed in the grid (pt-BR, as the grid shows them) into the types the providers bind.</summary>
public static class ConsoleEditValues
{
    private static readonly string[] DateFormats =
    [
        "dd/MM/yyyy", "dd/MM/yyyy HH:mm", "dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-ddTHH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
    ];

    private static readonly string[] OffsetFormats =
    [
        "dd/MM/yyyy HH:mm zzz", "dd/MM/yyyy HH:mm:ss zzz", "dd/MM/yyyy HH:mm:ss.FFFFFFF zzz",
        "yyyy-MM-dd HH:mm:sszzz", "yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", "yyyy-MM-ddTHH:mm:sszzz", "yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz",
    ];

    /// <summary>
    /// The value of <paramref name="text"/> for a column of <paramref name="kind"/>: null text is SQL NULL; text is kept as
    /// typed; numbers take ',' as the decimal separator (or '.' when there is no ','), no thousands separators; dates
    /// dd/MM/yyyy [HH:mm[:ss[.fffffff]]] (or ISO); booleans true/false/1/0.
    /// </summary>
    public static bool TryParse(string? text, ConsoleValueKind kind, CultureInfo culture, out object? value, out ConsoleEditErrorKind problem)
    {
        ArgumentNullException.ThrowIfNull(culture);
        value = null;
        problem = default;
        if (text is null)
        {
            return true;
        }

        if (kind is ConsoleValueKind.Text or ConsoleValueKind.Other)
        {
            value = text;
            return true;
        }

        var trimmed = text.Trim();
        switch (kind)
        {
            case ConsoleValueKind.Integer:
                if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                {
                    value = integer;
                    return true;
                }

                if (decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var big))
                {
                    value = big;
                    return true;
                }

                problem = ConsoleEditErrorKind.InvalidInteger;
                return false;

            case ConsoleValueKind.Decimal:
                if (decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, NumberCulture(trimmed, culture), out var number))
                {
                    value = number;
                    return true;
                }

                problem = ConsoleEditErrorKind.InvalidNumber;
                return false;

            case ConsoleValueKind.Float:
                if (double.TryParse(trimmed, NumberStyles.Float, NumberCulture(trimmed, culture), out var real) && double.IsFinite(real))
                {
                    value = real;
                    return true;
                }

                problem = ConsoleEditErrorKind.InvalidNumber;
                return false;

            case ConsoleValueKind.Boolean:
                switch (trimmed.ToLowerInvariant())
                {
                    case "true" or "1":
                        value = true;
                        return true;
                    case "false" or "0":
                        value = false;
                        return true;
                    default:
                        problem = ConsoleEditErrorKind.InvalidBoolean;
                        return false;
                }

            case ConsoleValueKind.Date:
                if (DateTime.TryParseExact(trimmed, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day.TimeOfDay == TimeSpan.Zero)
                {
                    value = day;
                    return true;
                }

                problem = ConsoleEditErrorKind.InvalidDate;
                return false;

            case ConsoleValueKind.DateTime:
            case ConsoleValueKind.DateTimeUtc:
                if (DateTime.TryParseExact(trimmed, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment))
                {
                    value = kind == ConsoleValueKind.DateTimeUtc ? DateTime.SpecifyKind(moment, DateTimeKind.Utc) : moment;
                    return true;
                }

                problem = ConsoleEditErrorKind.InvalidDate;
                return false;

            case ConsoleValueKind.DateTimeOffset:
                if (DateTimeOffset.TryParseExact(trimmed, OffsetFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offset))
                {
                    value = offset;
                    return true;
                }

                problem = ConsoleEditErrorKind.InvalidDate;
                return false;

            case ConsoleValueKind.Time:
                if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out var time) && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1))
                {
                    value = time;
                    return true;
                }

                problem = ConsoleEditErrorKind.InvalidTime;
                return false;

            default:
                value = text;
                return true;
        }
    }

    /// <summary>"1234,5" is pt-BR; "1234.5" (no comma) is read with '.' as the decimal point.</summary>
    private static CultureInfo NumberCulture(string text, CultureInfo culture) =>
        text.Contains(',', StringComparison.Ordinal) ? culture : CultureInfo.InvariantCulture;
}

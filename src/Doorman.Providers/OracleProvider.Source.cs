using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Doorman.Core;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers;

public sealed partial class OracleProvider
{
    /// <summary>Most source lines read per object part (view text, package spec, package body...).</summary>
    internal const int MaxSourceLines = 50_000;

    private const string FindColumnsSql = """
        SELECT c.owner, c.table_name, c.column_name, c.data_type, c.char_length, c.data_length, c.data_precision, c.data_scale
        FROM all_tab_columns c
        WHERE c.table_name NOT LIKE 'BIN$%'
          AND c.column_name LIKE :pattern
        """;

    private const string SourceObjectsSql = """
        SELECT o.owner, o.object_name, o.object_type,
               CASE WHEN o.owner = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') THEN 1 ELSE 0 END AS is_current
        FROM all_objects o
        WHERE o.object_name = :name
          AND o.object_type IN ('VIEW', 'PROCEDURE', 'FUNCTION', 'PACKAGE', 'PACKAGE BODY', 'TRIGGER')
        """;

    private const string ProgramSourceSql = """
        SELECT s.text
        FROM all_source s
        WHERE s.owner = :owner AND s.name = :name AND s.type = :type
        ORDER BY s.line
        FETCH FIRST :max_lines ROWS ONLY
        """;

    private const string ViewSourceSql = "SELECT v.text FROM all_views v WHERE v.owner = :owner AND v.view_name = :name";

    /// <summary>Object types in the order they are preferred when one name exists as several types.</summary>
    private static readonly string[] SourceTypeOrder =
        ["PACKAGE", "PACKAGE BODY", "PROCEDURE", "FUNCTION", "TRIGGER", "VIEW"];

    private static readonly Regex WrappedHeader = new(
        @"\bwrapped\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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
                FormatColumnType(
                    r.GetString(3), r.GetIntOrNull(4), r.GetIntOrNull(5), r.GetIntOrNull(6), r.GetIntOrNull(7))),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ObjectSource?> GetSourceAsync(
        ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken)
    {
        var name = TableNameParser.Parse(objectName, DatabaseKind.Oracle);
        await using var connection = await OpenAsync(profile, password, cancellationToken);

        var candidates = await MetadataQuery.ListAsync(
            connection,
            name.Schema is null ? SourceObjectsSql : SourceObjectsSql + " AND o.owner = :owner",
            name.Schema is null ? [("name", name.Name)] : [("name", name.Name), ("owner", name.Schema)],
            r => new ObjectRef(r.GetString(0), r.GetString(1), r.GetString(2), r.GetIntOrNull(3) == 1),
            cancellationToken);
        if (candidates.Count == 0)
        {
            return null;
        }

        var owners = candidates.Select(c => c.Owner).Distinct(StringComparer.Ordinal).ToList();
        var owner = owners.Count == 1
            ? owners[0]
            : candidates.FirstOrDefault(c => c.IsCurrent)?.Owner
                ?? throw new InvalidOperationException("The object name exists in several schemas. Use SCHEMA.NAME.");
        var types = candidates.Where(c => c.Owner == owner).Select(c => c.Type).ToList();
        var parts = SourceTypeOrder.Where(types.Contains).ToList();

        // A package is its spec followed by its body (when visible); any other object is a single part.
        var selected = parts[0] == "PACKAGE" || parts[0] == "PACKAGE BODY"
            ? parts.Where(p => p.StartsWith("PACKAGE", StringComparison.Ordinal)).ToList()
            : [parts[0]];

        var lines = new List<string>();
        var wrapped = false;
        foreach (var type in selected)
        {
            var part = await ReadSourceLinesAsync(connection, owner, name.Name, type, cancellationToken);
            wrapped |= IsWrapped(part);
            lines.AddRange(part);
        }

        return new ObjectSource
        {
            Schema = owner,
            Name = candidates.First(c => c.Owner == owner).Name,
            Type = selected[0],
            Lines = wrapped ? [] : lines,
            IsEncrypted = wrapped,
        };
    }

    /// <summary>The ALL_TAB_COLUMNS query for <see cref="FindColumnsAsync"/>. Pattern and schema are bound, never concatenated.</summary>
    internal static (string Sql, IReadOnlyList<(string Name, object? Value)> Parameters) BuildFindColumnsQuery(
        string pattern, string? schema, int limit)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be at least 1.");
        }

        var sql = FindColumnsSql;
        var parameters = new List<(string Name, object? Value)> { ("pattern", pattern.ToUpperInvariant()) };
        if (schema is not null)
        {
            sql += " AND c.owner = :owner";
            parameters.Add(("owner", schema.ToUpperInvariant()));
        }

        // The current schema first, so the first rows are the ones the AI most likely means.
        sql += " ORDER BY CASE WHEN c.owner = SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') THEN 0 ELSE 1 END,"
            + " c.owner, c.table_name, c.column_id FETCH FIRST :max_results ROWS ONLY";
        parameters.Add(("max_results", limit));
        return (sql, parameters);
    }

    /// <summary>Data type as the AI reads it: VARCHAR2(50), NUMBER(10,2), RAW(16).</summary>
    internal static string FormatColumnType(string dataType, int? charLength, int? dataLength, int? precision, int? scale)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (dataType)
        {
            case "VARCHAR2" or "NVARCHAR2" or "CHAR" or "NCHAR" when charLength is > 0:
                return string.Create(inv, $"{dataType}({charLength})");
            case "RAW" when dataLength is > 0:
                return string.Create(inv, $"RAW({dataLength})");
            case "NUMBER" when precision is not null:
                return scale is > 0
                    ? string.Create(inv, $"NUMBER({precision},{scale})")
                    : string.Create(inv, $"NUMBER({precision})");
            default:
                return dataType;
        }
    }

    /// <summary>Wrapped PL/SQL (<c>wrapped</c> on the header line) has no readable source.</summary>
    internal static bool IsWrapped(IReadOnlyList<string> lines) =>
        lines.Count > 0 && WrappedHeader.IsMatch(lines[0]);

    /// <summary>Splits stored text into lines without their line terminators.</summary>
    internal static IEnumerable<string> SplitText(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');

    private static async Task<List<string>> ReadSourceLinesAsync(
        DbConnection connection, string owner, string name, string type, CancellationToken ct)
    {
        if (type == "VIEW")
        {
            // ALL_VIEWS.TEXT is a LONG: the driver must be told to fetch all of it.
            var texts = await MetadataQuery.ListAsync(
                connection,
                ViewSourceSql,
                OwnerAndName(owner, name),
                r => r.GetStringOrNull(0) ?? string.Empty,
                ct,
                command => ((OracleCommand)command).InitialLONGFetchSize = -1);
            return texts.SelectMany(SplitText).ToList();
        }

        var rows = await MetadataQuery.ListAsync(
            connection,
            ProgramSourceSql,
            [("owner", owner), ("name", name), ("type", type), ("max_lines", MaxSourceLines)],
            r => r.GetStringOrNull(0) ?? string.Empty,
            ct);
        return rows.SelectMany(SplitText).ToList();
    }
}

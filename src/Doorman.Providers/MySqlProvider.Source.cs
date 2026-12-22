using Doorman.Core;

namespace Doorman.Providers;

public sealed partial class MySqlProvider
{
    internal const string FindColumnsSql = $"""
        SELECT c.TABLE_SCHEMA, c.TABLE_NAME, c.COLUMN_NAME, c.COLUMN_TYPE
        FROM information_schema.COLUMNS c
        WHERE LOWER(c.COLUMN_NAME) LIKE LOWER(@pattern)
          AND ((@schema IS NULL AND c.TABLE_SCHEMA {UserSchemaFilter}) OR c.TABLE_SCHEMA = @schema)
        ORDER BY c.TABLE_SCHEMA, c.TABLE_NAME, c.ORDINAL_POSITION
        LIMIT @limit
        """;

    /// <summary>What has a source, in the order that decides between objects of the same name.</summary>
    private static readonly (string Type, string Sql, int DefinitionColumn)[] SourceTypes =
    [
        ("VIEW", "SELECT TABLE_SCHEMA, TABLE_NAME FROM information_schema.VIEWS WHERE TABLE_SCHEMA = COALESCE(@schema, DATABASE()) AND TABLE_NAME = @name", 1),
        ("PROCEDURE", RoutineSql + " AND ROUTINE_TYPE = 'PROCEDURE'", 2),
        ("FUNCTION", RoutineSql + " AND ROUTINE_TYPE = 'FUNCTION'", 2),
        ("TRIGGER", "SELECT TRIGGER_SCHEMA, TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = COALESCE(@schema, DATABASE()) AND TRIGGER_NAME = @name", 2),
        ("EVENT", "SELECT EVENT_SCHEMA, EVENT_NAME FROM information_schema.EVENTS WHERE EVENT_SCHEMA = COALESCE(@schema, DATABASE()) AND EVENT_NAME = @name", 3),
    ];

    private const string RoutineSql =
        "SELECT ROUTINE_SCHEMA, ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = COALESCE(@schema, DATABASE()) AND ROUTINE_NAME = @name";

    /// <inheritdoc />
    public async Task<IReadOnlyList<ColumnMatch>> FindColumnsAsync(
        ConnectionProfile profile, string? password, string pattern, string? schema, int limit,
        CancellationToken cancellationToken)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be at least 1.");
        }

        await using var connection = await OpenAsync(profile, password, readOnly: true, cancellationToken);
        return await MetadataQuery.ListAsync(
            connection,
            FindColumnsSql,
            [("@pattern", pattern), ("@schema", schema), ("@limit", limit)],
            r => new ColumnMatch(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)),
            cancellationToken,
            PrepareCommand);
    }

    /// <summary>
    /// SHOW CREATE of a view, procedure, function, trigger or event, whose name is first found in information_schema and
    /// only then written, quoted, in the statement. The server hides the body (NULL) from a user who may not see it.
    /// </summary>
    /// <inheritdoc />
    public async Task<ObjectSource?> GetSourceAsync(
        ConnectionProfile profile, string? password, string objectName, CancellationToken cancellationToken)
    {
        var name = TableNameParser.Parse(objectName, DatabaseKind.MySql);
        await using var connection = await OpenAsync(profile, password, readOnly: true, cancellationToken);
        foreach (var (type, sql, definitionColumn) in SourceTypes)
        {
            var found = await MetadataQuery.ListAsync(
                connection,
                sql,
                [("@schema", name.Schema), ("@name", name.Name)],
                r => (Schema: r.GetString(0), Name: r.GetString(1)),
                cancellationToken,
                PrepareCommand);
            if (found.Count == 0)
            {
                continue;
            }

            var match = found.Find(o => o.Name == name.Name) is { Name: not null } exact ? exact : found[0];
            var definition = (await MetadataQuery.ListAsync(
                connection,
                $"SHOW CREATE {type} {MySqlNames.QuoteQualified(match.Schema, match.Name)}",
                [],
                r => r.GetStringOrNull(definitionColumn),
                cancellationToken)).FirstOrDefault();
            return new ObjectSource
            {
                Schema = match.Schema,
                Name = match.Name,
                Type = type,
                Lines = definition is null ? [] : SplitDefinition(definition),
                IsEncrypted = definition is null,
            };
        }

        return null;
    }

    /// <summary>Splits a definition into lines without their line terminators.</summary>
    internal static IReadOnlyList<string> SplitDefinition(string definition) =>
        definition.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n').Split('\n');
}

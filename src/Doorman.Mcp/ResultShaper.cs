using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Doorman.Core;
using ModelContextProtocol.Protocol;

namespace Doorman.Mcp;

/// <summary>
/// Builds the JSON text of every tool result (docs/PLAN.md section 6). It has no HTTP dependency,
/// so the shapes can be unit-tested directly. Property names are camelCase and enums are strings.
/// </summary>
internal static class ResultShaper
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static CallToolResult Success(JsonObject payload) => Build(payload, isError: false);

    internal static CallToolResult Failure(string outcome, string? reason, string? detail, string message) =>
        Build(FailurePayload(outcome, reason, detail, message), isError: true);

    /// <summary>A gateway refusal or failure, as an error result with the reason the AI needs.</summary>
    internal static CallToolResult Refused<T>(GatewayResult<T> result) =>
        Build(
            FailurePayload(
                result.Outcome.ToString(),
                result.Reason?.ToString(),
                result.Detail,
                result.Message ?? "The request was not executed."),
            isError: true);

    internal static JsonObject FailurePayload(string outcome, string? reason, string? detail, string message) =>
        new()
        {
            ["outcome"] = outcome,
            ["reason"] = reason,
            ["detail"] = detail,
            ["message"] = message,
        };

    internal static JsonObject Connections(IReadOnlyList<ConnectionSummary> connections)
    {
        var items = new JsonArray();
        foreach (var connection in connections)
        {
            items.Add(new JsonObject
            {
                ["name"] = connection.Name,
                ["kind"] = connection.Kind.ToString(),
                ["environment"] = connection.Environment.ToString(),
                ["description"] = connection.Description,
                ["instructions"] = connection.Instructions,
                ["maxRows"] = connection.MaxRows,
                ["allowedOperations"] = StringArray(connection.AllowedOperations),
                ["approvalRequired"] = StringArray(connection.ApprovalRequired),
            });
        }

        return new JsonObject { ["connections"] = items };
    }

    internal static JsonObject SavedQueries(IReadOnlyList<SavedQuerySummary> queries)
    {
        var items = new JsonArray();
        foreach (var query in queries)
        {
            var parameters = new JsonArray();
            foreach (var parameter in query.Parameters)
            {
                parameters.Add(new JsonObject
                {
                    ["name"] = parameter.Name,
                    ["type"] = parameter.Type.ToString().ToLowerInvariant(),
                    ["required"] = parameter.Required,
                    ["defaultValue"] = parameter.DefaultValue,
                });
            }

            items.Add(new JsonObject
            {
                ["name"] = query.Name,
                ["description"] = query.Description,
                ["connection"] = query.ConnectionName,
                ["parameters"] = parameters,
            });
        }

        return new JsonObject { ["savedQueries"] = items };
    }

    /// <summary>
    /// The arguments of run_saved_query as plain values for the gateway: text, long, decimal and null. Booleans,
    /// objects and arrays are passed on as they are, so that the gateway refuses them as the wrong type.
    /// </summary>
    internal static IReadOnlyDictionary<string, object?> ToParameterValues(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (arguments is null)
        {
            return values;
        }

        foreach (var (name, element) in arguments)
        {
            values[name] = element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
                JsonValueKind.Number when element.TryGetDecimal(out var number) => number,
                JsonValueKind.Number => element.GetDouble(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => element,
            };
        }

        return values;
    }

    internal static JsonObject Tables(IReadOnlyList<TableInfo> tables)
    {
        var items = new JsonArray();
        foreach (var table in tables)
        {
            items.Add(new JsonObject
            {
                ["schema"] = table.Schema,
                ["name"] = table.Name,
                ["type"] = table.Type,
                ["comment"] = table.Comment,
            });
        }

        return new JsonObject { ["tables"] = items };
    }

    /// <summary>Matches returned when find_columns may have more (the gateway returns at most this many).</summary>
    internal const int MaxColumnMatches = 200;

    internal static JsonObject Columns(IReadOnlyList<ColumnMatch> matches)
    {
        var items = new JsonArray();
        foreach (var match in matches)
        {
            items.Add(new JsonObject
            {
                ["schema"] = match.Schema,
                ["table"] = match.Table,
                ["column"] = match.Column,
                ["dataType"] = match.DataType,
            });
        }

        return new JsonObject
        {
            ["columns"] = items,
            ["count"] = matches.Count,
            ["truncated"] = matches.Count >= MaxColumnMatches,
        };
    }

    internal static JsonObject Source(ObjectSource source)
    {
        var end = source.StartLine + source.Lines.Count - 1;
        var payload = new JsonObject
        {
            ["schema"] = source.Schema,
            ["name"] = source.Name,
            ["type"] = source.Type,
            ["isEncrypted"] = source.IsEncrypted,
            ["startLine"] = source.StartLine,
            ["lineCount"] = source.Lines.Count,
            ["totalLines"] = source.TotalLines,
            ["nextStartLine"] = source.Lines.Count > 0 && end < source.TotalLines ? end + 1 : null,
            ["lines"] = StringArray(source.Lines),
        };

        if (source.IsEncrypted)
        {
            payload["message"] =
                "The source of this object is encrypted or wrapped by the database, so it cannot be read.";
        }

        return payload;
    }

    internal static JsonObject Table(TableDescription table)
    {
        var columns = new JsonArray();
        foreach (var column in table.Columns)
        {
            columns.Add(new JsonObject
            {
                ["name"] = column.Name,
                ["dataType"] = column.DataType,
                ["isNullable"] = column.IsNullable,
                ["length"] = OptionalInt(column.Length),
                ["precision"] = OptionalInt(column.Precision),
                ["scale"] = OptionalInt(column.Scale),
                ["comment"] = column.Comment,
            });
        }

        var foreignKeys = new JsonArray();
        foreach (var foreignKey in table.ForeignKeys)
        {
            foreignKeys.Add(new JsonObject
            {
                ["name"] = foreignKey.Name,
                ["columns"] = StringArray(foreignKey.Columns),
                ["referencedTable"] = foreignKey.ReferencedTable,
                ["referencedColumns"] = StringArray(foreignKey.ReferencedColumns),
            });
        }

        var indexes = new JsonArray();
        foreach (var index in table.Indexes)
        {
            indexes.Add(new JsonObject
            {
                ["name"] = index.Name,
                ["columns"] = StringArray(index.Columns),
                ["isUnique"] = index.IsUnique,
            });
        }

        return new JsonObject
        {
            ["schema"] = table.Schema,
            ["name"] = table.Name,
            ["type"] = table.Type,
            ["comment"] = table.Comment,
            ["columns"] = columns,
            ["primaryKey"] = StringArray(table.PrimaryKey),
            ["foreignKeys"] = foreignKeys,
            ["indexes"] = indexes,
        };
    }

    /// <summary>The run_query result: the query shape plus the elapsed time measured by the MCP layer.</summary>
    internal static JsonObject QueryOutput(QueryResult result, long elapsedMs)
    {
        var payload = QueryObject(result);
        payload["elapsedMs"] = elapsedMs;
        return payload;
    }

    /// <summary>The explain_query result: the plan lines (first column of every row) plus the elapsed time.</summary>
    internal static JsonObject PlanOutput(QueryResult result, long elapsedMs) =>
        new()
        {
            ["plan"] = StringArray(result.Rows.Select(row => Convert.ToString(row.FirstOrDefault(), CultureInfo.InvariantCulture) ?? string.Empty)),
            ["elapsedMs"] = elapsedMs,
        };

    internal static JsonObject Execution(ExecutionResult result)
    {
        var statements = new JsonArray();
        foreach (var statement in result.Statements)
        {
            var item = new JsonObject
            {
                ["index"] = statement.Index,
                ["kind"] = statement.Kind.ToString(),
            };

            if (statement.AffectedRows is { } affectedRows)
            {
                item["affectedRows"] = affectedRows;
            }

            if (statement.Result is { } rows)
            {
                item["result"] = QueryObject(rows);
            }

            item["elapsedMs"] = statement.ElapsedMs;
            statements.Add(item);
        }

        return new JsonObject
        {
            ["committed"] = result.Committed,
            ["statements"] = statements,
        };
    }

    /// <summary>Maps one normalized provider value to JSON (docs/PLAN.md section 6, value conversion).</summary>
    internal static JsonNode? Value(object? value) => value switch
    {
        null => null,
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        byte or short or int or long => JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
        decimal number => JsonValue.Create(number),
        double number when double.IsFinite(number) => JsonValue.Create(number),
        DateTime moment => JsonValue.Create(moment.ToString("O", CultureInfo.InvariantCulture)),
        DateTimeOffset moment => JsonValue.Create(moment.ToString("O", CultureInfo.InvariantCulture)),
        TimeSpan span => JsonValue.Create(span.ToString("c", CultureInfo.InvariantCulture)),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    private static JsonObject QueryObject(QueryResult result)
    {
        var columns = new JsonArray();
        foreach (var column in result.Columns)
        {
            columns.Add(new JsonObject
            {
                ["name"] = column.Name,
                ["type"] = column.DataType,
            });
        }

        var rows = new JsonArray();
        foreach (var row in result.Rows)
        {
            var cells = new JsonArray();
            foreach (var cell in row)
            {
                cells.Add(Value(cell));
            }

            rows.Add(cells);
        }

        return new JsonObject
        {
            ["columns"] = columns,
            ["rows"] = rows,
            ["rowCount"] = result.Rows.Count,
            ["truncated"] = result.Truncated,
            ["maskedColumns"] = StringArray(result.MaskedColumns),
        };
    }

    private static JsonArray StringArray(IEnumerable<string> values) =>
        new(values.Select(value => (JsonNode?)value).ToArray());

    private static JsonNode? OptionalInt(int? value) => value is null ? null : JsonValue.Create(value.Value);

    private static CallToolResult Build(JsonObject payload, bool isError) =>
        new()
        {
            Content = [new TextContentBlock { Text = payload.ToJsonString(SerializerOptions) }],
            IsError = isError,
        };
}

using System.Text.Json.Nodes;
using Doorman.Core;
using ModelContextProtocol.Protocol;

namespace Doorman.Mcp.Tests;

public sealed class ResultShaperTests
{
    [Fact]
    public void ParameterValuesKeepStructuredJsonAsAnElementSoTheGatewayRefusesIt()
    {
        var arguments = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(
            "{\"A\":{\"x\":1},\"B\":[1],\"C\":true,\"D\":12345678901234567890}")!;

        var values = ResultShaper.ToParameterValues(arguments);

        Assert.IsType<System.Text.Json.JsonElement>(values["A"]);
        Assert.IsType<System.Text.Json.JsonElement>(values["B"]);
        Assert.Equal(true, values["C"]);
        Assert.Equal(12345678901234567890m, values["D"]);
    }

    [Fact]
    public void ExplainShapesOnePlanLinePerRow()
    {
        var result = new QueryResult
        {
            Columns = [new ColumnInfo("PLAN", "TEXT")],
            Rows = [new object?[] { "SELECT STATEMENT" }, new object?[] { "  TABLE ACCESS FULL" }, new object?[] { null }],
        };

        var payload = ParseObject(ResultShaper.PlanOutput(result, 12));

        Assert.Equal(["SELECT STATEMENT", "  TABLE ACCESS FULL", string.Empty], payload["plan"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(12, payload["elapsedMs"]!.GetValue<long>());
        Assert.False(payload.ContainsKey("rows"));
    }

    [Fact]
    public void RunQueryShapesColumnsRowsAndMetadata()
    {
        var result = new QueryResult
        {
            Columns =
            [
                new ColumnInfo("ID", "NUMBER"),
                new ColumnInfo("NOME", "VARCHAR2"),
                new ColumnInfo("VALOR", "NUMBER"),
                new ColumnInfo("CRIADO", "DATE"),
            ],
            Rows =
            [
                new object?[] { 1L, "Ana", 2.50m, new DateTime(2026, 11, 27, 10, 30, 0, DateTimeKind.Unspecified) },
                new object?[] { null, null, null, null },
            ],
            MaskedColumns = ["NOME"],
            Truncated = true,
        };

        var payload = ParseObject(ResultShaper.QueryOutput(result, 35));

        Assert.Equal(2, payload["rowCount"]!.GetValue<int>());
        Assert.True(payload["truncated"]!.GetValue<bool>());
        Assert.Equal(35, payload["elapsedMs"]!.GetValue<long>());
        Assert.Equal("NOME", payload["maskedColumns"]![0]!.GetValue<string>());
        Assert.Equal("NUMBER", payload["columns"]![0]!["type"]!.GetValue<string>());

        var rows = payload["rows"]!.AsArray();
        Assert.Equal(1L, rows[0]![0]!.GetValue<long>());
        Assert.Equal("Ana", rows[0]![1]!.GetValue<string>());
        Assert.Equal(2.5m, rows[0]![2]!.GetValue<decimal>());
        Assert.StartsWith("2026-11-27T10:30:00", rows[0]![3]!.GetValue<string>());
        Assert.Null(rows[1]![0]);
    }

    [Fact]
    public void ExecuteSqlShapesTwoStatements()
    {
        var result = new ExecutionResult
        {
            Committed = true,
            Statements =
            [
                new StatementResult { Index = 0, Kind = StatementKind.Update, AffectedRows = 3, ElapsedMs = 12 },
                new StatementResult
                {
                    Index = 1,
                    Kind = StatementKind.Select,
                    Result = new QueryResult { Columns = [new ColumnInfo("N", "NUMBER")], Rows = [new object?[] { 7L }] },
                    ElapsedMs = 5,
                },
            ],
        };

        var payload = ParseObject(ResultShaper.Execution(result));

        Assert.True(payload["committed"]!.GetValue<bool>());
        var statements = payload["statements"]!.AsArray();
        Assert.Equal(2, statements.Count);

        Assert.Equal("Update", statements[0]!["kind"]!.GetValue<string>());
        Assert.Equal(3, statements[0]!["affectedRows"]!.GetValue<int>());
        Assert.Null(statements[0]!["result"]);

        Assert.Equal("Select", statements[1]!["kind"]!.GetValue<string>());
        Assert.Null(statements[1]!["affectedRows"]);
        Assert.Equal(1, statements[1]!["result"]!["rowCount"]!.GetValue<int>());
        Assert.Equal(7L, statements[1]!["result"]!["rows"]![0]![0]!.GetValue<long>());
    }

    [Fact]
    public void ListConnectionsNeverExposesHostOrUser()
    {
        var connections = new List<ConnectionSummary>
        {
            new()
            {
                Name = "VENDAS",
                Kind = DatabaseKind.SqlServer,
                Environment = EnvironmentKind.Production,
                Description = "Production copy",
                Instructions = "Orders tables start with ORD_.",
                MaxRows = 100,
                AllowedOperations = ["SELECT", "UPDATE"],
                ApprovalRequired = ["SELECT"],
            },
        };

        var payload = ParseObject(ResultShaper.Connections(connections));

        var item = payload["connections"]!.AsArray()[0]!;
        Assert.Equal("VENDAS", item["name"]!.GetValue<string>());
        Assert.Equal("SqlServer", item["kind"]!.GetValue<string>());
        Assert.Equal("Production", item["environment"]!.GetValue<string>());
        Assert.Equal("Production copy", item["description"]!.GetValue<string>());
        Assert.Equal("Orders tables start with ORD_.", item["instructions"]!.GetValue<string>());
        Assert.Equal(100, item["maxRows"]!.GetValue<int>());
        Assert.Equal(2, item["allowedOperations"]!.AsArray().Count);
        Assert.Equal("SELECT", item["approvalRequired"]![0]!.GetValue<string>());
        Assert.Null(item["host"]);
        Assert.Null(item["dataSource"]);
        Assert.Null(item["username"]);
        Assert.Null(item["password"]);
    }

    [Fact]
    public void RefusedResultCarriesOutcomeReasonDetailAndMessage()
    {
        var refused = GatewayResult<QueryResult>.Failure(
            RequestOutcome.Blocked,
            BlockReason.RunQueryRequiresSingleSelect,
            "run_query accepts one SELECT. Use execute_sql for changes.",
            "UPDATE");

        var result = ResultShaper.Refused(refused);

        Assert.True(result.IsError == true);
        var payload = ParseObject(result);
        Assert.Equal("Blocked", payload["outcome"]!.GetValue<string>());
        Assert.Equal("RunQueryRequiresSingleSelect", payload["reason"]!.GetValue<string>());
        Assert.Equal("UPDATE", payload["detail"]!.GetValue<string>());
        Assert.Equal("run_query accepts one SELECT. Use execute_sql for changes.", payload["message"]!.GetValue<string>());
    }

    [Fact]
    public void FailurePayloadUsesNullForMissingFields()
    {
        var result = ResultShaper.Failure("Failed", null, null, "Something went wrong.");

        Assert.True(result.IsError == true);
        var payload = ParseObject(result);
        Assert.Null(payload["reason"]);
        Assert.Null(payload["detail"]);
        Assert.Equal("Something went wrong.", payload["message"]!.GetValue<string>());
    }

    [Fact]
    public void SuccessResultIsNotAnError()
    {
        var result = ResultShaper.Success(new JsonObject { ["ok"] = true });

        Assert.True(result.IsError == false);
        Assert.Equal("{\"ok\":true}", ((TextContentBlock)result.Content[0]).Text);
    }

    [Fact]
    public void ScalarValuesKeepTheirJsonTypes()
    {
        Assert.Null(ResultShaper.Value(null));
        Assert.Equal("\"texto\"", Json(ResultShaper.Value("texto")));
        Assert.Equal("true", Json(ResultShaper.Value(true)));
        Assert.Equal("42", Json(ResultShaper.Value(42L)));
        Assert.Equal("7", Json(ResultShaper.Value(7)));
        Assert.Equal("2.5", Json(ResultShaper.Value(2.5m)));
        Assert.Equal("1.5", Json(ResultShaper.Value(1.5d)));
        Assert.Equal("\"NaN\"", Json(ResultShaper.Value(double.NaN)));
        Assert.Equal("\"2026-11-27T10:30:00.0000000\"", Json(ResultShaper.Value(new DateTime(2026, 11, 27, 10, 30, 0))));
        Assert.Equal(
            "\"2026-11-27T10:30:00.0000000-03:00\"",
            Json(ResultShaper.Value(new DateTimeOffset(2026, 11, 27, 10, 30, 0, TimeSpan.FromHours(-3)))));
        Assert.Equal("\"01:02:03\"", Json(ResultShaper.Value(new TimeSpan(1, 2, 3))));
    }

    [Fact]
    public void TableDescriptionIncludesKeysAndIndexes()
    {
        var table = new TableDescription
        {
            Schema = "APP",
            Name = "PEDIDO",
            Type = "TABLE",
            Columns = [new ColumnDescription { Name = "ID", DataType = "NUMBER", Precision = 10, Scale = 0 }],
            PrimaryKey = ["ID"],
            ForeignKeys = [new ForeignKeyDescription("FK_PEDIDO_CLIENTE", ["CLIENTE_ID"], "CLIENTE", ["ID"])],
            Indexes = [new IndexDescription("IX_PEDIDO", ["CLIENTE_ID"], false)],
        };

        var payload = ParseObject(ResultShaper.Table(table));

        Assert.Equal("ID", payload["primaryKey"]![0]!.GetValue<string>());
        Assert.Equal("CLIENTE", payload["foreignKeys"]![0]!["referencedTable"]!.GetValue<string>());
        Assert.False(payload["indexes"]![0]!["isUnique"]!.GetValue<bool>());
        Assert.Equal(10, payload["columns"]![0]!["precision"]!.GetValue<int>());
        Assert.Null(payload["columns"]![0]!["length"]);
    }

    private static JsonObject ParseObject(CallToolResult result) =>
        JsonNode.Parse(((TextContentBlock)result.Content[0]).Text)!.AsObject();

    private static JsonObject ParseObject(JsonObject payload) => JsonNode.Parse(payload.ToJsonString())!.AsObject();

    private static string Json(JsonNode? node) => node?.ToJsonString() ?? "null";
}

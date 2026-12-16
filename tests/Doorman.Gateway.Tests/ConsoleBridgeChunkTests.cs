namespace Doorman.Gateway.Tests;

using System.Globalization;
using System.Text.Json;
using Doorman.Core;

/// <summary>
/// Phase 4.1 messages of the Console bridge: what the page may send (text parts, run, plan, cancel, shortcuts, result
/// buttons) and the content the app sends in parts (editor text, result rows), always under the 64K cap.
/// </summary>
public sealed class ConsoleBridgeChunkTests
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private static ConsolePageMessage Parse(string json)
    {
        Assert.True(ConsoleBridge.TryParse(json, out var message, out var error, out _), error);
        return message!;
    }

    private static string Envelope(string type, string payload) => "{\"v\":1,\"type\":\"" + type + "\",\"payload\":" + payload + "}";

    [Fact]
    public void Page_commands_are_read_into_their_records()
    {
        Assert.Equal(
            new ConsolePageText(null, "t1", 0, 2, "SELECT 1"),
            Parse(Envelope("text", """{"tab":"t1","part":0,"parts":2,"text":"SELECT 1"}""")));
        Assert.Equal(
            new ConsolePageRun(null, "t1", true, 3, 9, 4),
            Parse(Envelope("run", """{"tab":"t1","mode":"current","selectionStart":3,"selectionEnd":9,"cursor":4}""")));
        Assert.Equal(
            new ConsolePageRun(null, "t2", false, 0, 0, 0),
            Parse(Envelope("run", """{"tab":"t2","mode":"all","selectionStart":0,"selectionEnd":0,"cursor":0}""")));
        Assert.Equal(
            new ConsolePageExplain(null, "t1", 1, 1, 1),
            Parse(Envelope("explain", """{"tab":"t1","selectionStart":1,"selectionEnd":1,"cursor":1}""")));
        Assert.IsType<ConsolePageCancel>(Parse(Envelope("cancel", "{}")));
        Assert.Equal(new ConsolePageCommand(null, "save"), Parse(Envelope("command", """{"name":"save"}""")));
        Assert.Equal(
            new ConsolePageResultAction(null, "t1", "r2", "csv"),
            Parse(Envelope("result-action", """{"tab":"t1","result":"r2","action":"csv"}""")));
        Assert.Equal(
            new ConsolePageCopyRows(null, "t1", "r1", 2, 5),
            Parse(Envelope("copy-rows", """{"tab":"t1","result":"r1","from":2,"to":5}""")));
    }

    [Theory]
    [InlineData("text", """{"tab":"t1","part":2,"parts":2,"text":""}""")]
    [InlineData("text", """{"tab":"t1","part":0,"parts":0,"text":""}""")]
    [InlineData("text", """{"tab":"t1","part":0,"parts":2000,"text":""}""")]
    [InlineData("text", """{"tab":"t 1","part":0,"parts":1,"text":""}""")]
    [InlineData("text", """{"tab":"t1","part":0,"parts":1}""")]
    [InlineData("run", """{"tab":"t1","mode":"some","selectionStart":0,"selectionEnd":0,"cursor":0}""")]
    [InlineData("run", """{"tab":"t1","mode":"all","selectionStart":-1,"selectionEnd":0,"cursor":0}""")]
    [InlineData("run", """{"tab":"t1","mode":"all","selectionStart":0,"selectionEnd":0,"cursor":1.5}""")]
    [InlineData("run", """{"tab":"t1","mode":"all","selectionStart":0,"selectionEnd":0}""")]
    [InlineData("run", """{"tab":"t1","mode":"all","selectionStart":0,"selectionEnd":0,"cursor":0,"sql":"DROP TABLE X"}""")]
    [InlineData("cancel", """{"now":true}""")]
    [InlineData("command", """{"name":"delete"}""")]
    [InlineData("result-action", """{"tab":"t1","result":"r1","action":"delete"}""")]
    [InlineData("result-action", """{"tab":"t1","result":"../r1","action":"csv"}""")]
    [InlineData("copy-rows", """{"tab":"t1","result":"r1","from":5,"to":2}""")]
    public void Page_commands_with_a_wrong_payload_are_refused(string type, string payload)
    {
        Assert.False(ConsoleBridge.TryParse(Envelope(type, payload), out var message, out var error, out _));

        Assert.Null(message);
        Assert.Equal(ConsoleBridge.InvalidMessage, error);
    }

    [Fact]
    public void A_long_database_error_still_reaches_the_page_cut_to_the_limit()
    {
        var error = new string('e', 20_000);

        var log = ConsoleBridge.Serialize(new ConsoleHostLog(null, "t1", true, "10:00:00", error));
        var marker = ConsoleBridge.Serialize(new ConsoleHostMarker(null, "t1", 3, 1, error));

        foreach (var json in new[] { log, marker })
        {
            using var document = JsonDocument.Parse(json);
            Assert.True(document.RootElement.GetProperty("payload").GetProperty("text").GetString()!.Length <= ConsoleBridge.MaxTextLength);
        }
    }

    [Fact]
    public void A_text_part_longer_than_the_chunk_is_refused()
    {
        var text = new string('x', ConsoleBridge.MaxTextChunk + 1);

        Assert.False(ConsoleBridge.TryParse(
            Envelope("text", "{\"tab\":\"t1\",\"part\":0,\"parts\":1,\"text\":\"" + text + "\"}"), out _, out _, out _));
    }

    [Fact]
    public void A_lone_surrogate_is_refused()
    {
        Assert.False(ConsoleBridge.TryParse(
            Envelope("text", """{"tab":"t1","part":0,"parts":1,"text":"\ud800"}"""), out _, out var error, out _));
        Assert.Equal(ConsoleBridge.InvalidMessage, error);
    }

    [Fact]
    public void Editor_text_crosses_in_parts_and_is_put_back_together()
    {
        // Accents and HTML-like characters are escaped to six characters each: the worst case for the size.
        var text = string.Concat(Enumerable.Repeat("SELECT 'ação <b>&</b>' FROM DUAL; -- 😀\r\n", 4000));

        var messages = ConsoleBridge.SerializeText("t1", text, replace: false);

        Assert.True(messages.Count > 1);
        Assert.All(messages, json => Assert.True(json.Length <= ConsoleBridge.MaxMessageLength));
        var rebuilt = string.Concat(messages.Select(json =>
        {
            using var document = JsonDocument.Parse(json);
            var payload = document.RootElement.GetProperty("payload");
            Assert.Equal("text", document.RootElement.GetProperty("type").GetString());
            Assert.Equal("load", payload.GetProperty("mode").GetString());
            Assert.Equal(messages.Count, payload.GetProperty("parts").GetInt32());
            return payload.GetProperty("text").GetString();
        }));
        Assert.Equal(text, rebuilt);
    }

    [Fact]
    public void Parts_never_split_a_surrogate_pair()
    {
        var text = "a" + string.Concat(Enumerable.Repeat("😀", 10));

        var parts = ConsoleBridge.SplitText(text, 4);

        Assert.Equal(text, string.Concat(parts));
        Assert.All(parts, part => Assert.False(part.Length > 0 && char.IsHighSurrogate(part[^1])));
        Assert.Equal([""], ConsoleBridge.SplitText("", 4));
    }

    [Fact]
    public void Text_from_the_page_is_assembled_in_order_only()
    {
        var assembler = new ConsoleTextAssembler();

        Assert.Null(assembler.Add(new ConsolePageText(null, "t1", 0, 3, "SELECT ")));
        Assert.Null(assembler.Add(new ConsolePageText(null, "t1", 1, 3, "* FROM ")));
        Assert.Equal("SELECT * FROM T", assembler.Add(new ConsolePageText(null, "t1", 2, 3, "T")));

        // A part out of order drops the text being assembled; a new part 0 starts again.
        Assert.Null(assembler.Add(new ConsolePageText(null, "t1", 0, 2, "A")));
        Assert.Null(assembler.Add(new ConsolePageText(null, "t2", 1, 2, "B")));
        Assert.Null(assembler.Add(new ConsolePageText(null, "t1", 1, 2, "C")));
        Assert.Equal("X", assembler.Add(new ConsolePageText(null, "t1", 0, 1, "X")));
    }

    [Fact]
    public void Result_rows_go_in_chunks_under_the_cap_with_every_row()
    {
        var rows = Enumerable.Range(0, 20_000)
            .Select(i => new object?[] { (long)i, "ação <script>\"x\"</script> " + i, i % 7 == 0 ? null : 12.5m, new DateTime(2026, 1, 2, 3, 4, 5) })
            .ToArray();
        var result = new QueryResult
        {
            Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("NOME", "VARCHAR2"), new ColumnInfo("VALOR", "NUMBER"), new ColumnInfo("DATA", "DATE")],
            Rows = rows,
            Truncated = true,
            MaskedColumns = ["NOME"],
        };

        var messages = ConsoleBridge.SerializeResult("t1", "r1", "Resultado 1", result, canFetchMore: true, value => ConsoleExport.Display(value, PtBr)).ToArray();

        Assert.All(messages, json => Assert.True(json.Length <= ConsoleBridge.MaxMessageLength));
        Assert.True(messages.Length > 3);

        using (var begin = JsonDocument.Parse(messages[0]))
        {
            var payload = begin.RootElement.GetProperty("payload");
            Assert.Equal("result-begin", begin.RootElement.GetProperty("type").GetString());
            Assert.Equal(20_000, payload.GetProperty("rows").GetInt32());
            Assert.True(payload.GetProperty("truncated").GetBoolean());
            Assert.True(payload.GetProperty("more").GetBoolean());
            var columns = payload.GetProperty("columns");
            Assert.True(columns[0].GetProperty("numeric").GetBoolean());
            Assert.True(columns[1].GetProperty("masked").GetBoolean());
            Assert.False(columns[3].GetProperty("numeric").GetBoolean());
        }

        var received = new List<JsonElement[]>();
        foreach (var json in messages[1..^1])
        {
            using var document = JsonDocument.Parse(json);
            Assert.Equal("result-rows", document.RootElement.GetProperty("type").GetString());
            received.AddRange(document.RootElement.GetProperty("payload").GetProperty("rows").EnumerateArray()
                .Select(row => row.EnumerateArray().Select(cell => cell.Clone()).ToArray()));
        }

        Assert.Equal(20_000, received.Count);
        Assert.Equal("0", received[0][0].GetString());
        Assert.Equal(JsonValueKind.Null, received[0][2].ValueKind);
        Assert.Equal("12,5", received[1][2].GetString());
        Assert.Equal("02/01/2026 03:04:05", received[1][3].GetString());
        Assert.Equal("ação <script>\"x\"</script> 19999", received[19_999][1].GetString());
        Assert.Contains("\"type\":\"result-end\"", messages[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_row_wider_than_one_message_is_cut_to_fit()
    {
        var wide = new string('ç', 4000);
        var result = new QueryResult
        {
            Columns = Enumerable.Range(0, 40).Select(i => new ColumnInfo("C" + i, "CLOB")).ToArray(),
            Rows = [Enumerable.Range(0, 40).Select(_ => (object?)wide).ToArray()],
        };

        var messages = ConsoleBridge.SerializeResult("t1", "r1", "R", result, false, value => ConsoleExport.Display(value, PtBr)).ToArray();

        Assert.Equal(3, messages.Length);
        Assert.All(messages, json => Assert.True(json.Length <= ConsoleBridge.MaxMessageLength));
        using var document = JsonDocument.Parse(messages[1]);
        var cells = document.RootElement.GetProperty("payload").GetProperty("rows")[0];
        Assert.Equal(40, cells.GetArrayLength());
        Assert.EndsWith("…", cells[0].GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Thousands_of_columns_continue_in_column_messages()
    {
        var result = new QueryResult
        {
            Columns = Enumerable.Range(0, 4096).Select(i => new ColumnInfo(new string('é', 120) + i, "NVARCHAR")).ToArray(),
            Rows = [],
        };

        var messages = ConsoleBridge.SerializeResult("t1", "r1", "R", result, false, value => ConsoleExport.Display(value, PtBr)).ToArray();

        Assert.True(messages.Length > 3);
        Assert.All(messages, json => Assert.True(json.Length <= ConsoleBridge.MaxMessageLength));
        var names = new List<string>();
        foreach (var json in messages[..^1])
        {
            using var document = JsonDocument.Parse(json);
            names.AddRange(document.RootElement.GetProperty("payload").GetProperty("columns").EnumerateArray()
                .Select(column => column.GetProperty("name").GetString()!));
        }

        Assert.Equal(4096, names.Count);
        Assert.EndsWith("4095", names[^1], StringComparison.Ordinal);
        Assert.Contains("\"type\":\"result-columns\"", messages[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Long_cells_are_cut_for_display_and_line_breaks_flattened()
    {
        var result = new QueryResult
        {
            Columns = [new ColumnInfo("TEXTO", "CLOB")],
            Rows = [[new string('a', 3000)], ["linha 1\r\nlinha 2\tfim"]],
        };

        var json = ConsoleBridge.SerializeResult("t1", "r1", "R", result, false, value => ConsoleExport.Display(value, PtBr)).ToArray()[1];

        using var document = JsonDocument.Parse(json);
        var rows = document.RootElement.GetProperty("payload").GetProperty("rows");
        Assert.Equal(ConsoleBridge.MaxCellDisplay, rows[0][0].GetString()!.Length);
        Assert.Equal("linha 1 linha 2 fim", rows[1][0].GetString());
    }

    [Fact]
    public void New_host_messages_have_the_documented_shapes()
    {
        Assert.Equal(
            """{"v":1,"type":"strings","payload":{"strings":{"messages":"Mensagens"}}}""",
            ConsoleBridge.Serialize(new ConsoleHostStrings(null, new Dictionary<string, string> { ["messages"] = "Mensagens" })));
        Assert.Equal(
            """{"v":1,"type":"state","payload":{"running":true}}""",
            ConsoleBridge.Serialize(new ConsoleHostState(null, true)));
        Assert.Equal(
            """{"v":1,"type":"marker","payload":{"tab":"t1","line":3,"column":1,"text":"x"}}""",
            ConsoleBridge.Serialize(new ConsoleHostMarker(null, "t1", 3, 1, "x")));
        Assert.Equal(
            """{"v":1,"type":"log","payload":{"tab":"t1","kind":"error","time":"10:00:00","text":"falhou"}}""",
            ConsoleBridge.Serialize(new ConsoleHostLog(null, "t1", true, "10:00:00", "falhou")));
        Assert.Equal(
            """{"v":1,"type":"show","payload":{"tab":"t1","panel":"plan"}}""",
            ConsoleBridge.Serialize(new ConsoleHostShow(null, "t1", ConsoleBridge.PlanResult)));
        Assert.Equal(
            """{"v":1,"type":"invoke","payload":{"action":"explain"}}""",
            ConsoleBridge.Serialize(new ConsoleHostInvoke(null, "explain")));
        Assert.Equal(
            """{"v":1,"type":"tab-activate","payload":{"tab":"t9"}}""",
            ConsoleBridge.Serialize(new ConsoleHostTabActivate(null, "t9")));
    }

    [Fact]
    public void Host_messages_refuse_unknown_string_keys_and_bad_ids()
    {
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(
            new ConsoleHostStrings(null, new Dictionary<string, string> { ["password"] = "x" })));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostTabClose(null, "t 1")));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostInvoke(null, "drop")));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostShow(null, "t1", "<plan>")));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(
            new ConsoleHostText(null, "t1", 0, 1, new string('a', ConsoleBridge.HostTextChunk + 1), false)));
    }
}

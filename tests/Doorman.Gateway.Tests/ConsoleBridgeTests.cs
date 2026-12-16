namespace Doorman.Gateway.Tests;

using System.Text.Json;
using Doorman.Core;

/// <summary>The typed JSON bridge between the app and the Console page: what the app accepts and what it sends.</summary>
public sealed class ConsoleBridgeTests
{
    [Fact]
    public void Ready_is_accepted()
    {
        Assert.True(ConsoleBridge.TryParse("""{"v":1,"type":"ready","payload":{}}""", out var message, out var error, out _));

        Assert.IsType<ConsolePageReady>(message);
        Assert.Null(error);
        Assert.Null(message!.Id);
    }

    [Fact]
    public void Echo_is_accepted_with_its_id_and_text()
    {
        Assert.True(ConsoleBridge.TryParse(
            """{"v":1,"type":"echo","id":"m-1_a","payload":{"text":"olá"}}""", out var message, out _, out var id));

        var echo = Assert.IsType<ConsolePageEcho>(message);
        Assert.Equal("m-1_a", echo.Id);
        Assert.Equal("m-1_a", id);
        Assert.Equal("olá", echo.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"ready\"")]
    [InlineData("""{"type":"ready","payload":{}}""")]
    [InlineData("""{"v":2,"type":"ready","payload":{}}""")]
    [InlineData("""{"v":"1","type":"ready","payload":{}}""")]
    [InlineData("""{"v":1.5,"type":"ready","payload":{}}""")]
    [InlineData("""{"v":1,"payload":{}}""")]
    [InlineData("""{"v":1,"type":5,"payload":{}}""")]
    [InlineData("""{"v":1,"type":"ready"}""")]
    [InlineData("""{"v":1,"type":"ready","payload":[]}""")]
    [InlineData("""{"v":1,"type":"ready","payload":{"x":1}}""")]
    [InlineData("""{"v":1,"type":"ready","payload":{},"extra":true}""")]
    [InlineData("""{"v":1,"v":1,"type":"ready","payload":{}}""")]
    [InlineData("""{"v":1,"type":"ready","id":"","payload":{}}""")]
    [InlineData("""{"v":1,"type":"ready","id":"a b","payload":{}}""")]
    [InlineData("""{"v":1,"type":"ready","id":7,"payload":{}}""")]
    [InlineData("""{"v":1,"type":"echo","payload":{}}""")]
    [InlineData("""{"v":1,"type":"echo","payload":{"text":1}}""")]
    [InlineData("""{"v":1,"type":"echo","payload":{"text":null}}""")]
    [InlineData("""{"v":1,"type":"echo","payload":{"text":"a","password":"x"}}""")]
    public void Invalid_messages_are_refused(string? json)
    {
        Assert.False(ConsoleBridge.TryParse(json, out var message, out var error, out _));

        Assert.Null(message);
        Assert.Equal(ConsoleBridge.InvalidMessage, error);
    }

    [Theory]
    [InlineData("execute")]
    [InlineData("connection")]
    [InlineData("READY")]
    public void Unknown_types_are_refused_keeping_the_id(string type)
    {
        var json = "{\"v\":1,\"type\":\"" + type + "\",\"id\":\"q1\",\"payload\":{}}";

        Assert.False(ConsoleBridge.TryParse(json, out var message, out var error, out var id));

        Assert.Null(message);
        Assert.Equal(ConsoleBridge.UnknownType, error);
        Assert.Equal("q1", id);
    }

    [Fact]
    public void Oversized_messages_and_texts_are_refused()
    {
        var longText = new string('a', ConsoleBridge.MaxTextLength + 1);
        Assert.False(ConsoleBridge.TryParse(
            "{\"v\":1,\"type\":\"echo\",\"payload\":{\"text\":\"" + longText + "\"}}", out _, out _, out _));

        var huge = "{\"v\":1,\"type\":\"ready\",\"payload\":{},\"pad\":\"" + new string(' ', ConsoleBridge.MaxMessageLength) + "\"}";
        Assert.False(ConsoleBridge.TryParse(huge, out _, out var error, out _));
        Assert.Equal(ConsoleBridge.InvalidMessage, error);
    }

    [Fact]
    public void Deep_nesting_is_refused()
    {
        var deep = new string('[', 50) + new string(']', 50);
        var json = "{\"v\":1,\"type\":\"echo\",\"payload\":{\"text\":" + deep + "}}";

        Assert.False(ConsoleBridge.TryParse(json, out _, out var error, out _));
        Assert.Equal(ConsoleBridge.InvalidMessage, error);
    }

    [Fact]
    public void Connection_message_carries_only_name_kind_and_environment()
    {
        var profile = new ConnectionProfile
        {
            Name = "VENDAS_PRD",
            Kind = DatabaseKind.SqlServer,
            Environment = EnvironmentKind.Production,
            DataSource = "db.local,1433",
            Database = "VENDAS",
            Username = "leitor",
            EncryptedPassword = [1, 2, 3],
            WriteUsername = "gravador",
            EncryptedWritePassword = [4, 5, 6],
            ExtraOptions = "Encrypt=True",
            AiInstructions = "instruções",
        };

        var json = ConsoleBridge.Serialize(new ConsoleHostConnection("c1", ConsoleConnectionView.From(profile)));

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("connection", root.GetProperty("type").GetString());
        Assert.Equal("c1", root.GetProperty("id").GetString());
        var connection = root.GetProperty("payload").GetProperty("connection");
        Assert.Equal(["name", "kind", "environment"], connection.EnumerateObject().Select(property => property.Name));
        Assert.Equal("VENDAS_PRD", connection.GetProperty("name").GetString());
        Assert.Equal("SqlServer", connection.GetProperty("kind").GetString());
        Assert.Equal("Production", connection.GetProperty("environment").GetString());
        foreach (var secret in new[] { "db.local", "leitor", "gravador", "Encrypt", "instru", "AQID", "BAUG" })
        {
            Assert.DoesNotContain(secret, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Host_messages_have_the_documented_shapes()
    {
        Assert.Equal(
            """{"v":1,"type":"connection","payload":{"connection":null}}""",
            ConsoleBridge.Serialize(new ConsoleHostConnection(null, null)));
        Assert.Equal(
            """{"v":1,"type":"theme","payload":{"theme":"dark"}}""",
            ConsoleBridge.Serialize(new ConsoleHostTheme(null, Dark: true)));
        Assert.Equal(
            """{"v":1,"type":"echo","id":"e1","payload":{"text":"oi"}}""",
            ConsoleBridge.Serialize(new ConsoleHostEcho("e1", "oi")));
        Assert.Equal(
            """{"v":1,"type":"error","id":"x","payload":{"code":"unknown-type"}}""",
            ConsoleBridge.Serialize(new ConsoleHostError("x", ConsoleBridge.UnknownType)));
    }

    [Fact]
    public void Edit_save_carries_the_changes()
    {
        const string json = """{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":2,"changes":[{"op":"update","row":3,"cells":[[1,"ação"],[2,null]]},{"op":"delete","row":4,"cells":[]},{"op":"insert","row":0,"cells":[[0,"7"]]}]}}""";

        Assert.True(ConsoleBridge.TryParse(json, out var message, out var error, out _), error);

        var save = Assert.IsType<ConsolePageEditSave>(message);
        Assert.Equal(("t1", "r1", "e1", 0, 2), (save.Tab, save.Result, save.Token, save.Part, save.Parts));
        Assert.Equal(ConsoleChangeKind.Update, save.Changes[0].Kind);
        Assert.Equal(3, save.Changes[0].Row);
        Assert.Equal([new ConsoleCellChange(1, "ação"), new ConsoleCellChange(2, null)], save.Changes[0].Cells);
        Assert.Equal(ConsoleChangeKind.Delete, save.Changes[1].Kind);
        Assert.Empty(save.Changes[1].Cells);
        Assert.Equal(ConsoleChangeKind.Insert, save.Changes[2].Kind);
    }

    [Fact]
    public void Reveal_and_copy_insert_are_accepted()
    {
        Assert.True(ConsoleBridge.TryParse("""{"v":1,"type":"reveal","payload":{"tab":"t1","result":"r1","column":2}}""", out var message, out _, out _));
        Assert.Equal(new ConsolePageReveal(null, "t1", "r1", 2), message);
        Assert.True(ConsoleBridge.TryParse("""{"v":1,"type":"copy-insert","payload":{"tab":"t1","result":"r1","from":0,"to":9}}""", out message, out _, out _));
        Assert.Equal(new ConsolePageCopyInsert(null, "t1", "r1", 0, 9), message);
    }

    [Theory]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":1,"parts":1,"changes":[{"op":"delete","row":0,"cells":[]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e 1","part":0,"parts":1,"changes":[{"op":"delete","row":0,"cells":[]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[{"op":"merge","row":0,"cells":[]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[{"op":"delete","row":0,"cells":[[1,"x"]]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[{"op":"update","row":-1,"cells":[[1,"x"]]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[{"op":"update","row":0,"cells":[[1,2]]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[{"op":"update","row":0,"cells":[[-1,"x"]]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[{"op":"update","row":0,"cells":[[1,"x","y"]]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[{"op":"update","row":0,"cells":[{"column":1}]}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","token":"e1","part":0,"parts":1,"changes":[{"op":"update","row":0,"cells":[],"sql":"DROP"}]}}""")]
    [InlineData("""{"v":1,"type":"edit-save","payload":{"tab":"t1","result":"r1","part":0,"parts":1,"changes":[{"op":"delete","row":0,"cells":[]}]}}""")]
    [InlineData("""{"v":1,"type":"reveal","payload":{"tab":"t1","result":"r1","column":"NOME"}}""")]
    [InlineData("""{"v":1,"type":"reveal","payload":{"tab":"t1","result":"r1","column":-1}}""")]
    [InlineData("""{"v":1,"type":"copy-insert","payload":{"tab":"t1","result":"r1","from":5,"to":4}}""")]
    [InlineData("""{"v":1,"type":"copy-insert","payload":{"tab":"t1","result":"r1","from":0}}""")]
    public void Invalid_edit_messages_are_refused(string json)
    {
        Assert.False(ConsoleBridge.TryParse(json, out var message, out _, out _));
        Assert.Null(message);
    }

    [Fact]
    public void A_value_longer_than_the_limit_is_refused()
    {
        var json = "{\"v\":1,\"type\":\"edit-save\",\"payload\":{\"tab\":\"t1\",\"result\":\"r1\",\"token\":\"e1\",\"part\":0,\"parts\":1,\"changes\":[{\"op\":\"update\",\"row\":0,\"cells\":[[1,\""
            + new string('a', ConsoleEditSql.MaxValueLength + 1) + "\"]]}]}}";

        Assert.False(ConsoleBridge.TryParse(json, out _, out _, out _));
    }

    [Fact]
    public void Edit_host_messages_have_the_documented_shapes()
    {
        Assert.Equal(
            """{"v":1,"type":"result-edit","payload":{"tab":"t1","result":"r1","token":"e1","editable":true,"reason":"","insert":true,"columns":["integer","masked"],"keys":[0]}}""",
            ConsoleBridge.Serialize(new ConsoleHostResultEdit(null, "t1", "r1", "e1", true, "", true, ["integer", "masked"], [0])));
        Assert.Equal(
            """{"v":1,"type":"edit-invalid","payload":{"tab":"t1","result":"r1","change":2,"column":-1,"text":"Linha n\u00E3o encontrada."}}""",
            ConsoleBridge.Serialize(new ConsoleHostEditInvalid(null, "t1", "r1", 2, -1, "Linha não encontrada.")));
        Assert.Equal(
            """{"v":1,"type":"edit-saved","payload":{"tab":"t1","result":"r1"}}""",
            ConsoleBridge.Serialize(new ConsoleHostEditSaved(null, "t1", "r1")));
    }

    [Fact]
    public void Edit_host_messages_with_unknown_codes_or_keys_are_not_sent()
    {
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostResultEdit(null, "t1", "r1", "e1", true, "", false, ["html"], [])));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostResultEdit(null, "t1", "r1", "e1", true, "", false, ["integer"], [1])));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostEditInvalid(null, "t1", "r1", -1, 0, "x")));
    }

    [Fact]
    public void Host_message_with_an_invalid_id_is_not_sent()
    {
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostEcho("bad id", "x")));
    }

    [Fact]
    public void Echo_round_trip_escapes_the_text()
    {
        const string text = "</script><b>\"x\"</b>";
        Assert.True(ConsoleBridge.TryParse(
            ConsoleBridge.Serialize(new ConsoleHostEcho(null, text)),
            out var message, out _, out _));

        Assert.Equal(text, Assert.IsType<ConsolePageEcho>(message).Text);
    }
}

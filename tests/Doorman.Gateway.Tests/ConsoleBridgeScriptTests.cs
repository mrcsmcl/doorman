namespace Doorman.Gateway.Tests;

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Doorman.Core;

/// <summary>Marks a test that runs the page's bridge.js under Node.js; skipped (not failed) when Node is not installed.</summary>
public sealed class NodeFactAttribute : FactAttribute
{
    public NodeFactAttribute()
    {
        if (!NodeRunner.IsAvailable)
        {
            Skip = "Node.js is not available.";
        }
    }
}

/// <summary>
/// The page side of the bridge (Web/Console/bridge.js), run in Node with a stand-in for WebView2: it accepts every message
/// the app serializes (chunked text and result rows included) and refuses malformed ones; what it sends is accepted by
/// <see cref="ConsoleBridge.TryParse"/>, and long editor text crosses in parts the app puts back together.
/// </summary>
public sealed class ConsoleBridgeScriptTests
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    [NodeFact]
    public void Page_accepts_every_message_the_app_sends()
    {
        var result = new QueryResult
        {
            Columns = [new ColumnInfo("ID", "NUMBER"), new ColumnInfo("NOME", "VARCHAR2")],
            Rows = Enumerable.Range(0, 5000).Select(i => new object?[] { (long)i, i % 3 == 0 ? null : "ação <b>" + i + "</b>" }).ToArray(),
            MaskedColumns = ["NOME"],
        };
        var host = new List<string>
        {
            ConsoleBridge.Serialize(new ConsoleHostConnection(null, new ConsoleConnectionView("VENDAS_DEV", DatabaseKind.Oracle, EnvironmentKind.Production))),
            ConsoleBridge.Serialize(new ConsoleHostTheme(null, true)),
            ConsoleBridge.Serialize(new ConsoleHostStrings(null, ConsoleBridge.StringKeys.ToDictionary(key => key, key => "Texto de " + key))),
            ConsoleBridge.Serialize(new ConsoleHostTabActivate(null, "t1")),
            ConsoleBridge.Serialize(new ConsoleHostTabClose(null, "t1")),
            ConsoleBridge.Serialize(new ConsoleHostState(null, false)),
            ConsoleBridge.Serialize(new ConsoleHostInvoke(null, "run-current")),
            ConsoleBridge.Serialize(new ConsoleHostMarker(null, "t1", 4, 2, "ORA-00942")),
            ConsoleBridge.Serialize(new ConsoleHostMarkerClear(null, "t1")),
            ConsoleBridge.Serialize(new ConsoleHostResultsClear(null, "t1")),
            ConsoleBridge.Serialize(new ConsoleHostLog(null, "t1", false, "10:00:01", "3 linhas")),
            ConsoleBridge.Serialize(new ConsoleHostShow(null, "t1", "messages")),
            ConsoleBridge.Serialize(new ConsoleHostError("x1", ConsoleBridge.UnknownType)),
        };
        host.AddRange(ConsoleBridge.SerializeText("t1", string.Concat(Enumerable.Repeat("SELECT 'ç😀' FROM DUAL;\n", 3000)), replace: true));
        host.AddRange(ConsoleBridge.SerializeResult("t1", "r1", "Resultado 1", result, true, value => ConsoleExport.Display(value, PtBr)));
        var wide = new QueryResult { Columns = Enumerable.Range(0, 2000).Select(i => new ColumnInfo(new string('é', 100) + i, "NVARCHAR")).ToArray() };
        host.AddRange(ConsoleBridge.SerializeResult("t1", "r2", "Resultado 2", wide, false, value => ConsoleExport.Display(value, PtBr)));
        Assert.Contains(host, json => json.Contains("\"type\":\"result-columns\"", StringComparison.Ordinal));

        var output = NodeRunner.Run(new { host, page = Array.Empty<object>() });

        var accepted = output.GetProperty("host").EnumerateArray().Select(item => item.GetBoolean()).ToArray();
        Assert.Equal(host.Count, accepted.Length);
        for (var i = 0; i < accepted.Length; i++)
        {
            Assert.True(accepted[i], "Refused: " + host[i][..Math.Min(120, host[i].Length)]);
        }
    }

    [NodeFact]
    public void Page_refuses_malformed_messages()
    {
        string[] host =
        [
            "not json",
            """{"v":2,"type":"theme","payload":{"theme":"dark"}}""",
            """{"v":1,"type":"run","payload":{}}""",
            """{"v":1,"type":"theme","payload":{"theme":"dark","x":1}}""",
            """{"v":1,"type":"theme","payload":{}}""",
            """{"v":1,"type":"invoke","payload":{"action":"drop"}}""",
            """{"v":1,"type":"strings","payload":{"strings":{"password":"x"}}}""",
            """{"v":1,"type":"text","payload":{"tab":"t1","part":1,"parts":1,"text":"","mode":"load"}}""",
            """{"v":1,"type":"text","payload":{"tab":"t 1","part":0,"parts":1,"text":"","mode":"load"}}""",
            """{"v":1,"type":"text","payload":{"tab":"t1","part":0,"parts":1,"text":"","mode":"eval"}}""",
            """{"v":1,"type":"result-rows","payload":{"tab":"t1","result":"r1","rows":[[1]]}}""",
            """{"v":1,"type":"result-rows","payload":{"tab":"t1","result":"r1","rows":[{"a":"b"}]}}""",
            """{"v":1,"type":"result-begin","payload":{"tab":"t1","result":"r1","title":"R","columns":[{"name":"A"}],"rows":0,"truncated":false,"more":false}}""",
            """{"v":1,"type":"marker","payload":{"tab":"t1","line":0,"column":1,"text":""}}""",
            """{"v":1,"type":"log","payload":{"tab":"t1","kind":"html","time":"","text":""}}""",
            "{\"v\":1,\"type\":\"result-rows\",\"payload\":{\"tab\":\"t1\",\"result\":\"r1\",\"rows\":[[\"" + new string('a', ConsoleBridge.MaxCellDisplay + 1) + "\"]]}}",
            "{\"v\":1,\"type\":\"echo\",\"payload\":{\"text\":\"" + new string('a', ConsoleBridge.MaxMessageLength) + "\"}}",
        ];

        var output = NodeRunner.Run(new { host, page = Array.Empty<object>() });

        var accepted = output.GetProperty("host").EnumerateArray().Select(item => item.GetBoolean()).ToArray();
        for (var i = 0; i < accepted.Length; i++)
        {
            Assert.False(accepted[i], "Accepted: " + host[i][..Math.Min(120, host[i].Length)]);
        }
    }

    [NodeFact]
    public void App_accepts_what_the_page_sends_and_rebuilds_long_text()
    {
        var text = string.Concat(Enumerable.Repeat("SELECT 'ação \"x\" 😀' FROM DUAL;\r\n", 5000));
        object[] page =
        [
            new { type = "ready", payload = new { } },
            new { type = "run", payload = new { tab = "t1", mode = "current", selectionStart = 0, selectionEnd = 0, cursor = 5 } },
            new { type = "explain", payload = new { tab = "t1", selectionStart = 0, selectionEnd = 3, cursor = 3 } },
            new { type = "cancel", payload = new { } },
            new { type = "command", payload = new { name = "format" } },
            new { type = "result-action", payload = new { tab = "t1", result = "r1", action = "more" } },
            new { type = "copy-rows", payload = new { tab = "t1", result = "r1", from = 0, to = 9 } },
        ];

        var output = NodeRunner.Run(new { host = Array.Empty<string>(), page, text = new { tab = "t1", value = text } });

        foreach (var sent in output.GetProperty("posted").EnumerateArray().Select(item => item.GetString()!))
        {
            Assert.True(sent.Length <= ConsoleBridge.MaxMessageLength);
            Assert.True(ConsoleBridge.TryParse(sent, out var message, out var error, out _), error + ": " + sent[..Math.Min(80, sent.Length)]);
            Assert.NotNull(message);
        }

        var assembler = new ConsoleTextAssembler();
        string? rebuilt = null;
        var parts = output.GetProperty("textParts").EnumerateArray().Select(item => item.GetString()!).ToArray();
        Assert.True(parts.Length > 1);
        foreach (var json in parts)
        {
            Assert.True(json.Length <= ConsoleBridge.MaxMessageLength);
            Assert.True(ConsoleBridge.TryParse(json, out var message, out var error, out _), error);
            rebuilt = assembler.Add(Assert.IsType<ConsolePageText>(message));
        }

        Assert.Equal(text, rebuilt);
    }
}

/// <summary>Runs bridge.js in Node's vm with a stand-in for window.chrome.webview, driven by a JSON request on stdin.</summary>
internal static class NodeRunner
{
    private const string Harness = """
        'use strict';
        const fs = require('fs');
        const vm = require('vm');
        const input = JSON.parse(fs.readFileSync(0, 'utf8'));
        const posted = [];
        const window = { chrome: { webview: { postMessage: (text) => posted.push(text), addEventListener: () => {} } } };
        vm.runInContext(fs.readFileSync(process.argv[2], 'utf8'), vm.createContext({ window }), { filename: 'bridge.js' });
        const bridge = window.doormanBridge;
        const host = input.host.map((text) => bridge.parse(text) !== null);
        for (const message of input.page) {
          bridge.send(message.type, message.payload, message.id);
        }
        const sentBefore = posted.length;
        if (input.text) {
          bridge.sendText(input.text.tab, input.text.value);
        }
        process.stdout.write(JSON.stringify({ host, posted: posted.slice(0, sentBefore), textParts: posted.slice(sentBefore) }));
        """;

    public static readonly bool IsAvailable = Probe();

    public static JsonElement Run(object request)
    {
        var folder = Path.Combine(Path.GetTempPath(), "doorman-bridge-js-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var harness = Path.Combine(folder, "harness.js");
            File.WriteAllText(harness, Harness, new UTF8Encoding(false));
            var start = new ProcessStartInfo("node")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = folder,
            };
            start.ArgumentList.Add(harness);
            start.ArgumentList.Add(BridgeScript);

            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            process.StandardInput.Write(JsonSerializer.Serialize(request));
            process.StandardInput.Close();
            if (!process.WaitForExit(60_000))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("Node did not finish.");
            }

            Assert.True(process.ExitCode == 0, errors.Result);
            return JsonDocument.Parse(output.Result).RootElement.Clone();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>bridge.js of the app, found from the test output up to the repository root.</summary>
    private static string BridgeScript
    {
        get
        {
            for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            {
                var candidate = Path.Combine(folder.FullName, "src", "Doorman.App", "Web", "Console", "bridge.js");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new FileNotFoundException("bridge.js not found above the test output.");
        }
    }

    private static bool Probe()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("node", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(10_000);
            return process.HasExited && process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

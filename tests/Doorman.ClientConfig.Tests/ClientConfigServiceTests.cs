using System.Text;
using System.Text.Json.Nodes;
using Doorman.ClientConfig;
using Doorman.Core;

namespace Doorman.ClientConfig.Tests;

public sealed class ClientConfigServiceTests : IDisposable
{
    private const int Port = 7499;
    private const string Token = "dmn_test_token_1";
    private const string NewToken = "dmn_test_token_2";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "doorman-cc-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCli _cli = new();

    public ClientConfigServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class FakeCli : IClaudeCli
    {
        public bool IsAvailable { get; set; }

        public int Calls { get; private set; }

        public bool ReplaceUserServer(string url, string token)
        {
            Calls++;
            return true;
        }
    }

    private ClientConfigService Service() =>
        new(ClientConfigEnvironment.ForRoot(_root, _cli), @"C:\App\Doorman.Bridge.exe", TimeProvider.System);

    private string P(params string[] parts) => Path.Combine([_root, .. parts]);

    private string Write(string relative, string content)
    {
        var path = P(relative.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static string[] Backups(string path) =>
        Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".doorman-bak-*");

    private ConfigFileTarget Target(AiClientKind tool, string path) => new(tool, path, File.Exists(path));

    [Fact]
    public void Detect_FindsOnlyToolsWhoseFolderExists()
    {
        Directory.CreateDirectory(P(".cursor"));
        Directory.CreateDirectory(P("AppData", "Roaming", "Claude"));
        Directory.CreateDirectory(P("AppData", "Local", "Packages", "Claude_abc", "LocalCache", "Roaming", "Claude"));
        Write(".claude.json", "{}");

        var found = Service().Detect();

        Assert.Equal(
            [AiClientKind.ClaudeCode, AiClientKind.ClaudeDesktop, AiClientKind.ClaudeDesktop, AiClientKind.Cursor],
            found.Select(t => t.Tool));
        Assert.All(found, t => Assert.StartsWith(_root, t.FilePath));
    }

    [Fact]
    public void Detect_ClaudeCodeWithoutFileNeedsTheCli()
    {
        Assert.Empty(Service().Detect());
        _cli.IsAvailable = true;
        Assert.Equal(AiClientKind.ClaudeCode, Assert.Single(Service().Detect()).Tool);
    }

    [Fact]
    public void Cursor_MergeKeepsOtherServersAndSettings()
    {
        var path = Write(".cursor/mcp.json", """{"mcpServers":{"other":{"url":"http://x/mcp"}},"extra":[1,2]}""");

        var result = Service().Write(Target(AiClientKind.Cursor, path), Port, Token);

        Assert.Equal(ConfigOutcome.Written, result.Outcome);
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("http://x/mcp", (string?)root["mcpServers"]!["other"]!["url"]);
        Assert.Equal("Bearer " + Token, (string?)root["mcpServers"]!["doorman"]!["headers"]!["Authorization"]);
        Assert.Equal(2, root["extra"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(AiClientKind.ClaudeCode, ".claude.json", "mcpServers", "type")]
    [InlineData(AiClientKind.VsCode, "AppData/Roaming/Code/User/mcp.json", "servers", "type")]
    [InlineData(AiClientKind.GeminiCli, ".gemini/settings.json", "mcpServers", "httpUrl")]
    [InlineData(AiClientKind.ClaudeDesktop, "AppData/Roaming/Claude/claude_desktop_config.json", "mcpServers", "command")]
    public void EachJsonTool_WritesItsShape(AiClientKind tool, string relative, string container, string marker)
    {
        var path = P(relative.Split('/'));
        var result = Service().Write(new ConfigFileTarget(tool, path, false), Port, Token);

        Assert.Equal(ConfigOutcome.Written, result.Outcome);
        Assert.Null(result.BackupPath);
        var entry = JsonNode.Parse(File.ReadAllText(path))![container]!["doorman"]!;
        Assert.NotNull(entry[marker]);
        Assert.Contains(Token, entry.ToJsonString());
    }

    [Fact]
    public void ClaudeDesktop_UsesTheBridgeWithTheTokenInTheEnvironment()
    {
        var path = P("AppData", "Roaming", "Claude", "claude_desktop_config.json");
        Service().Write(new ConfigFileTarget(AiClientKind.ClaudeDesktop, path, false), Port, Token);

        var entry = JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!["doorman"]!;
        Assert.Equal(@"C:\App\Doorman.Bridge.exe", (string?)entry["command"]);
        Assert.Equal("http://127.0.0.1:7499/mcp", (string?)entry["args"]![1]);
        Assert.Equal(Token, (string?)entry["env"]!["DOORMAN_TOKEN"]);
    }

    [Fact]
    public void ClaudeCode_UpdatesUserAndEveryProjectScopeAndNothingElse()
    {
        var path = Write(".claude.json", """
            {
              "numStartups": 3,
              "mcpServers": { "doorman": { "type": "http", "url": "http://127.0.0.1:1/mcp" }, "keep": { "command": "x" } },
              "projects": {
                "C:/a": { "mcpServers": { "doorman": { "type": "http", "url": "old" }, "other": { "command": "y" } }, "allowedTools": [] },
                "C:/b": { "mcpServers": { "doorman": { "type": "http", "url": "old" } } },
                "C:/c": { "mcpServers": { "only": { "command": "z" } } },
                "C:/d": { "history": [] }
              }
            }
            """);

        var result = Service().Write(Target(AiClientKind.ClaudeCode, path), Port, Token);

        Assert.Equal(ConfigOutcome.Written, result.Outcome);
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(3, (int)root["numStartups"]!);
        foreach (var node in new[] { root["mcpServers"]!, root["projects"]!["C:/a"]!["mcpServers"]!, root["projects"]!["C:/b"]!["mcpServers"]! })
        {
            Assert.Equal("Bearer " + Token, (string?)node["doorman"]!["headers"]!["Authorization"]);
        }

        Assert.Equal("x", (string?)root["mcpServers"]!["keep"]!["command"]);
        Assert.Equal("y", (string?)root["projects"]!["C:/a"]!["mcpServers"]!["other"]!["command"]);
        Assert.Null(root["projects"]!["C:/c"]!["mcpServers"]!["doorman"]);
        Assert.Null(root["projects"]!["C:/d"]!["mcpServers"]);
    }

    [Fact]
    public void ClaudeCode_WithoutFileUsesTheCliOnce()
    {
        _cli.IsAvailable = true;
        var path = P(".claude.json");

        var result = Service().Write(new ConfigFileTarget(AiClientKind.ClaudeCode, path, false), Port, Token);

        Assert.True(result.ViaCli);
        Assert.Equal(1, _cli.Calls);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ClaudeCode_WithFileNeverUsesTheCli()
    {
        _cli.IsAvailable = true;
        var path = Write(".claude.json", "{}");

        Service().Write(Target(AiClientKind.ClaudeCode, path), Port, Token);

        Assert.Equal(0, _cli.Calls);
    }

    [Fact]
    public void Write_BacksUpBeforeTheFirstChange()
    {
        const string original = """{"mcpServers":{"other":{"url":"u"}}}""";
        var path = Write(".cursor/mcp.json", original);

        var result = Service().Write(Target(AiClientKind.Cursor, path), Port, Token);

        var backup = Assert.Single(Backups(path));
        Assert.Equal(backup, result.BackupPath);
        Assert.Equal(original, File.ReadAllText(backup));
    }

    [Fact]
    public void Write_IsIdempotent()
    {
        var path = Write(".cursor/mcp.json", """{"mcpServers":{"other":{"url":"u"}}}""");
        var service = Service();
        service.Write(Target(AiClientKind.Cursor, path), Port, Token);
        var after = File.ReadAllBytes(path);

        var again = service.Write(Target(AiClientKind.Cursor, path), Port, Token);

        Assert.Equal(ConfigOutcome.AlreadyUpToDate, again.Outcome);
        Assert.Equal(after, File.ReadAllBytes(path));
        Assert.Single(Backups(path));
    }

    [Fact]
    public void Write_KeepsLineEndingsIndentBomAndAccents()
    {
        var path = P(".gemini", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = "{\r\n    \"mcpServers\": {\r\n        \"configuração\": { \"httpUrl\": \"u\" }\r\n    }\r\n}\r\n";
        File.WriteAllBytes(path, [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(original)]);

        Service().Write(Target(AiClientKind.GeminiCli, path), Port, Token);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("configuração", text);
        Assert.Contains("\r\n        \"doorman\"", text.Replace("\r\n    \"mcpServers\"", "\r\n    \"mcpServers\""));
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        Assert.EndsWith("\r\n", text);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"mcpServers": 5}""")]
    public void InvalidJson_IsLeftUntouchedWithoutBackup(string content)
    {
        var path = Write(".cursor/mcp.json", content);
        var before = File.ReadAllBytes(path);

        var result = Service().Write(Target(AiClientKind.Cursor, path), Port, Token);

        Assert.Equal(ConfigOutcome.InvalidFile, result.Outcome);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Backups(path));
    }

    [Fact]
    public void JsonWithComments_IsLeftUntouched()
    {
        var path = Write("AppData/Roaming/Code/User/mcp.json", "{\n  // mine\n  \"servers\": {}\n}\n");
        var before = File.ReadAllBytes(path);

        var result = Service().Write(Target(AiClientKind.VsCode, path), Port, Token);

        Assert.Equal(ConfigOutcome.UnsupportedFormat, result.Outcome);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Preview_ShowsOnlyTheDoormanEntryWithoutTheToken()
    {
        var path = Write(".cursor/mcp.json", """{"mcpServers":{"other":{"url":"secretish"},"doorman":{"url":"old","headers":{"Authorization":"Bearer old_token_value"}}}}""");

        var preview = Service().Preview(Target(AiClientKind.Cursor, path), Port, Token);

        Assert.Equal(ConfigOutcome.Written, preview.Outcome);
        Assert.True(preview.EntryExists);
        Assert.DoesNotContain(Token, preview.Diff);
        Assert.DoesNotContain("old_token_value", preview.Diff);
        Assert.DoesNotContain("secretish", preview.Diff);
        Assert.Contains("Bearer " + ClientConfigEntries.TokenPlaceholder, preview.Diff);
        Service().Write(Target(AiClientKind.Cursor, path), Port, Token);
        Assert.Equal(ConfigOutcome.AlreadyUpToDate, Service().Preview(Target(AiClientKind.Cursor, path), Port, Token).Outcome);
    }

    [Fact]
    public void Refresh_RewritesOnlyExistingEntries()
    {
        var path = Write(".cursor/mcp.json", """{"mcpServers":{"other":{"url":"u"}}}""");
        var service = Service();

        var missing = service.Refresh(new ClientConfigTarget("Cursor", path, DateTimeOffset.UtcNow), Port, NewToken);
        Assert.Equal(ConfigOutcome.NoEntry, missing.Outcome);
        Assert.Null(JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!["doorman"]);

        service.Write(Target(AiClientKind.Cursor, path), Port, Token);
        var refreshed = service.Refresh(new ClientConfigTarget("Cursor", path, DateTimeOffset.UtcNow), Port, NewToken);

        Assert.Equal(ConfigOutcome.Written, refreshed.Outcome);
        Assert.Contains(NewToken, File.ReadAllText(path));
        Assert.DoesNotContain(Token, File.ReadAllText(path));
    }

    [Fact]
    public void Refresh_OfAStoredFileThatIsNowBroken_ReportsAndKeepsIt()
    {
        var path = Write(".cursor/mcp.json", "{ broken");

        var result = Service().Refresh(new ClientConfigTarget("Cursor", path, DateTimeOffset.UtcNow), Port, NewToken);

        Assert.Equal(ConfigOutcome.InvalidFile, result.Outcome);
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    [Fact]
    public void Refresh_OfADeletedFile_DoesNotCreateIt()
    {
        var path = P(".cursor", "mcp.json");

        var result = Service().Refresh(new ClientConfigTarget("Cursor", path, DateTimeOffset.UtcNow), Port, NewToken);

        Assert.Equal(ConfigOutcome.NoEntry, result.Outcome);
        Assert.False(File.Exists(path));
    }

    // ---- Codex (TOML) ------------------------------------------------------------------------------------

    [Fact]
    public void Codex_AppendsTheTableAndKeepsTheRest()
    {
        const string original = "model = \"x\"\r\n\r\n[mcp_servers.other]\r\ncommand = \"npx\"\r\nargs = [\r\n  \"a\",\r\n]\r\n";
        var path = Write(".codex/config.toml", original);

        var result = Service().Write(Target(AiClientKind.CodexCli, path), Port, Token);

        Assert.Equal(ConfigOutcome.Written, result.Outcome);
        var text = File.ReadAllText(path);
        Assert.StartsWith(original, text);
        Assert.Contains("[mcp_servers.doorman]\r\nurl = \"http://127.0.0.1:7499/mcp\"\r\nhttp_headers = { Authorization = \"Bearer " + Token + "\" }\r\n", text);
        Assert.Single(Backups(path));
    }

    [Fact]
    public void Codex_ReplacesTheTableWithItsSubtablesAndKeepsNeighbours()
    {
        var path = Write(".codex/config.toml", """
            [mcp_servers.first]
            command = "a"

            # about doorman
            [mcp_servers.doorman]
            url = "old"
            startup_timeout_sec = 5

            [mcp_servers.doorman.env]
            X = "1"

            [mcp_servers.last]
            command = "b"
            """.Replace("\r\n", "\n"));

        var result = Service().Write(Target(AiClientKind.CodexCli, path), Port, Token);

        Assert.Equal(ConfigOutcome.Written, result.Outcome);
        var text = File.ReadAllText(path);
        Assert.Contains("[mcp_servers.first]", text);
        Assert.Contains("[mcp_servers.last]", text);
        Assert.Contains("# about doorman", text);
        Assert.DoesNotContain("old", text);
        Assert.DoesNotContain("startup_timeout_sec", text);
        Assert.DoesNotContain("[mcp_servers.doorman.env]", text);
        Assert.Equal(1, text.Split("[mcp_servers.doorman]").Length - 1);
        Assert.True(text.IndexOf("[mcp_servers.doorman]", StringComparison.Ordinal) < text.IndexOf("[mcp_servers.last]", StringComparison.Ordinal));
    }

    [Fact]
    public void Codex_IsIdempotentAndRefreshChangesTheToken()
    {
        var path = Write(".codex/config.toml", "model = \"x\"\n");
        var service = Service();
        service.Write(Target(AiClientKind.CodexCli, path), Port, Token);
        var after = File.ReadAllBytes(path);

        Assert.Equal(ConfigOutcome.AlreadyUpToDate, service.Write(Target(AiClientKind.CodexCli, path), Port, Token).Outcome);
        Assert.Equal(after, File.ReadAllBytes(path));

        var refreshed = service.Refresh(new ClientConfigTarget("CodexCli", path, DateTimeOffset.UtcNow), Port, NewToken);
        Assert.Equal(ConfigOutcome.Written, refreshed.Outcome);
        Assert.Contains(NewToken, File.ReadAllText(path));
        Assert.DoesNotContain(Token, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("[mcp_servers\nurl = 1")]
    [InlineData("just words")]
    [InlineData("a = \"unterminated")]
    [InlineData("a = [1,\n2")]
    public void InvalidToml_IsLeftUntouchedWithoutBackup(string content)
    {
        var path = Write(".codex/config.toml", content);
        var before = File.ReadAllBytes(path);

        var result = Service().Write(Target(AiClientKind.CodexCli, path), Port, Token);

        Assert.Equal(ConfigOutcome.InvalidFile, result.Outcome);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Backups(path));
    }

    [Fact]
    public void Codex_MultilineValuesWithBracketsAreNotTakenForTables()
    {
        var path = Write(".codex/config.toml", "notes = \"\"\"\n[mcp_servers.doorman]\nnot a table\n\"\"\"\nlist = [\n  \"[x]\",\n]\n");

        var result = Service().Write(Target(AiClientKind.CodexCli, path), Port, Token);

        Assert.Equal(ConfigOutcome.Written, result.Outcome);
        Assert.Contains("not a table", File.ReadAllText(path));
    }

    [Fact]
    public void Codex_DoormanDefinedAsDottedKeys_IsNotTouched()
    {
        var path = Write(".codex/config.toml", "[mcp_servers]\ndoorman = { url = \"u\" }\n");
        var before = File.ReadAllBytes(path);

        var result = Service().Write(Target(AiClientKind.CodexCli, path), Port, Token);

        Assert.Equal(ConfigOutcome.UnsupportedFormat, result.Outcome);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // ---- Shared files and snippets -----------------------------------------------------------------------

    [Fact]
    public void Bookkeeping_AFileBelongsToTheLastClientThatWroteIt()
    {
        var a = Client("A", new ClientConfigTarget("Cursor", @"C:\X\mcp.json", DateTimeOffset.UtcNow));
        var b = Client("B");
        var written = new[] { new ClientConfigTarget("Cursor", @"c:\x\MCP.json", DateTimeOffset.UtcNow) };

        var changed = ConfigTargetBookkeeping.ApplyWrite([a, b], b.Id, written);

        Assert.Empty(changed.Single(c => c.Id == a.Id).ConfigTargets);
        Assert.Single(changed.Single(c => c.Id == b.Id).ConfigTargets);
    }

    [Fact]
    public void Bookkeeping_RewritingTheSameFileDoesNotDuplicateTheTarget()
    {
        var a = Client("A", new ClientConfigTarget("Cursor", @"C:\X\mcp.json", DateTimeOffset.UtcNow.AddDays(-1)));
        var written = new[] { new ClientConfigTarget("Cursor", @"C:\X\mcp.json", DateTimeOffset.UtcNow) };

        var changed = ConfigTargetBookkeeping.ApplyWrite([a], a.Id, written);

        Assert.Equal(written[0].WrittenAt, Assert.Single(Assert.Single(changed).ConfigTargets).WrittenAt);
    }

    [Fact]
    public void Environment_ForRootMapsEveryFolderUnderTheRootAndCallsNoCli()
    {
        var environment = ClientConfigEnvironment.ForRoot(_root);

        Assert.StartsWith(_root, environment.UserProfile);
        Assert.StartsWith(_root, environment.AppData);
        Assert.StartsWith(_root, environment.LocalAppData);
        Assert.True(environment.IsIsolated);
        Assert.False(environment.Cli.IsAvailable);
        Assert.Throws<InvalidOperationException>(() => environment.Cli.ReplaceUserServer("u", "t"));
    }

    [Fact]
    public void ProcessClaudeCli_FindsTheExecutableOnlyOnTheGivenPath()
    {
        Assert.Null(ProcessClaudeCli.FindOnPath(P("nothing")));
        Directory.CreateDirectory(P("bin"));
        File.WriteAllText(P("bin", "claude.cmd"), "");

        Assert.Equal(P("bin", "claude.cmd"), ProcessClaudeCli.FindOnPath(P("none") + ";" + P("bin")));
    }

    [Fact]
    public void ManualSnippet_UsesTheSameEntryThatIsWritten()
    {
        var snippet = JsonNode.Parse(ClientConfigEntries.ManualSnippet(AiClientKind.Cursor, Port, Token, "b.exe"))!;
        var path = Write(".cursor/mcp.json", "{}");
        Service().Write(Target(AiClientKind.Cursor, path), Port, Token);

        Assert.True(JsonNode.DeepEquals(snippet, JsonNode.Parse(File.ReadAllText(path))));
    }

    private static AiClient Client(string name, params ClientConfigTarget[] targets) => new()
    {
        Name = name,
        TokenHash = [1],
        TokenPrefix = "dmn_",
        ConfigTargets = targets,
    };
}

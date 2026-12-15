using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Doorman.Core;

namespace Doorman.ClientConfig;

/// <summary>
/// Finds the AI tools installed on this machine and writes (or refreshes) the "doorman" server in their
/// configuration files. A write merges into the existing file, keeps everything else, backs the file up
/// before the first change, does nothing when the entry is already right, and never touches a file it
/// cannot parse.
/// </summary>
public sealed partial class ClientConfigService
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly ClientConfigEnvironment _environment;
    private readonly string _bridgePath;
    private readonly TimeProvider _time;

    public ClientConfigService(ClientConfigEnvironment environment, string bridgePath, TimeProvider time)
    {
        _environment = environment;
        _bridgePath = bridgePath;
        _time = time;
    }

    [GeneratedRegex(@"(Bearer\s+)[^""'\s]+")]
    private static partial Regex BearerPattern();

    /// <summary>The tools whose folder (or file) exists. Claude Desktop may appear twice (regular and Store install).</summary>
    public IReadOnlyList<ConfigFileTarget> Detect()
    {
        var found = new List<ConfigFileTarget>();
        var home = _environment.UserProfile;

        var claudeJson = Path.Combine(home, ".claude.json");
        if (File.Exists(claudeJson) || _environment.Cli.IsAvailable)
        {
            found.Add(new ConfigFileTarget(AiClientKind.ClaudeCode, claudeJson, File.Exists(claudeJson)));
        }

        AddIfFolder(found, AiClientKind.ClaudeDesktop, Path.Combine(_environment.AppData, "Claude"), "claude_desktop_config.json");

        var packages = Path.Combine(_environment.LocalAppData, "Packages");
        if (Directory.Exists(packages))
        {
            foreach (var package in Directory.EnumerateDirectories(packages, "Claude_*").Order(StringComparer.OrdinalIgnoreCase))
            {
                AddIfFolder(found, AiClientKind.ClaudeDesktop, Path.Combine(package, "LocalCache", "Roaming", "Claude"), "claude_desktop_config.json");
            }
        }

        AddIfFolder(found, AiClientKind.Cursor, Path.Combine(home, ".cursor"), "mcp.json");
        AddIfFolder(found, AiClientKind.VsCode, Path.Combine(_environment.AppData, "Code", "User"), "mcp.json");
        AddIfFolder(found, AiClientKind.CodexCli, Path.Combine(home, ".codex"), "config.toml");
        AddIfFolder(found, AiClientKind.GeminiCli, Path.Combine(home, ".gemini"), "settings.json");
        return found;
    }

    /// <summary>What a write would change in the file (add or update the entry).</summary>
    public ConfigPreview Preview(ConfigFileTarget target, int port, string token) =>
        ToPreview(target.Tool, target.FilePath, Plan(target.Tool, target.FilePath, port, token, updateOnly: false));

    /// <summary>Adds or updates the "doorman" entry. Claude Code without a config file yet goes through its CLI, when there is one.</summary>
    public ConfigWriteResult Write(ConfigFileTarget target, int port, string token)
    {
        if (target.Tool == AiClientKind.ClaudeCode
            && !File.Exists(target.FilePath)
            && _environment.Cli.IsAvailable
            && TryCli(port, token))
        {
            return new ConfigWriteResult(target.Tool, target.FilePath, ConfigOutcome.Written, null, ViaCli: true);
        }

        return Apply(target.Tool, target.FilePath, port, token, updateOnly: false);
    }

    /// <summary>Updates the entries that already exist in a file Doorman wrote before (token rotation). Never adds one.</summary>
    public ConfigWriteResult Refresh(ClientConfigTarget stored, int port, string token)
    {
        if (!Enum.TryParse<AiClientKind>(stored.Tool, out var tool))
        {
            return new ConfigWriteResult(AiClientKind.Other, stored.FilePath, ConfigOutcome.Failed, null);
        }

        return Apply(tool, stored.FilePath, port, token, updateOnly: true);
    }

    private static void AddIfFolder(List<ConfigFileTarget> found, AiClientKind tool, string folder, string fileName)
    {
        if (Directory.Exists(folder))
        {
            var file = Path.Combine(folder, fileName);
            found.Add(new ConfigFileTarget(tool, file, File.Exists(file)));
        }
    }

    private bool TryCli(int port, string token)
    {
        try
        {
            return _environment.Cli.ReplaceUserServer(ClientConfigEntries.Url(port), token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private ConfigWriteResult Apply(AiClientKind tool, string path, int port, string token, bool updateOnly)
    {
        // Planned again here, from the file as it is now: a preview shown earlier may be stale.
        var plan = Plan(tool, path, port, token, updateOnly);
        if (plan.Outcome != ConfigOutcome.Written || plan.NewBytes is null)
        {
            return new ConfigWriteResult(tool, path, plan.Outcome, null);
        }

        try
        {
            string? backup = null;
            if (File.Exists(path))
            {
                backup = BackupPath(path);
                File.Copy(path, backup, overwrite: false);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".doorman-tmp";
            File.WriteAllBytes(temp, plan.NewBytes);
            File.Move(temp, path, overwrite: true);
            return new ConfigWriteResult(tool, path, ConfigOutcome.Written, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ConfigWriteResult(tool, path, ConfigOutcome.Failed, null);
        }
    }

    private string BackupPath(string path)
    {
        var stamp = _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var candidate = $"{path}.doorman-bak-{stamp}";
        for (var n = 2; File.Exists(candidate); n++)
        {
            candidate = $"{path}.doorman-bak-{stamp}-{n}";
        }

        return candidate;
    }

    private static ConfigPreview ToPreview(AiClientKind tool, string path, FilePlan plan) =>
        new(tool, path, plan.Outcome, plan.EntryExists, plan.Diff);

    private sealed record FilePlan(ConfigOutcome Outcome, bool EntryExists, byte[]? NewBytes, string Diff);

    private static FilePlan Rejected(ConfigOutcome outcome) => new(outcome, false, null, "");

    private FilePlan Plan(AiClientKind tool, string path, int port, string token, bool updateOnly)
    {
        string? text = null;
        var hasBom = false;
        try
        {
            if (File.Exists(path))
            {
                var bytes = File.ReadAllBytes(path);
                hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                text = StrictUtf8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
            }
        }
        catch (DecoderFallbackException)
        {
            return Rejected(ConfigOutcome.InvalidFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Rejected(ConfigOutcome.Failed);
        }

        return tool == AiClientKind.CodexCli
            ? PlanToml(text, hasBom, port, token, updateOnly)
            : PlanJson(tool, text, hasBom, port, token, updateOnly);
    }

    // ---- JSON -------------------------------------------------------------------------------------------

    private FilePlan PlanJson(AiClientKind tool, string? text, bool hasBom, int port, string token, bool updateOnly)
    {
        var entry = ClientConfigEntries.JsonEntry(tool, port, token, _bridgePath);
        if (entry is null)
        {
            return Rejected(ConfigOutcome.Failed);
        }

        JsonObject root;
        if (string.IsNullOrWhiteSpace(text))
        {
            root = [];
        }
        else
        {
            if (HasComments(text))
            {
                return Rejected(ConfigOutcome.UnsupportedFormat);
            }

            try
            {
                if (JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true }) is not JsonObject parsed)
                {
                    return Rejected(ConfigOutcome.InvalidFile);
                }

                root = parsed;
            }
            catch (JsonException)
            {
                return Rejected(ConfigOutcome.InvalidFile);
            }
        }

        var key = ClientConfigEntries.ContainerKey(tool);
        var slots = new List<(string Label, JsonObject Servers)>();
        var diff = new StringBuilder();
        var anyExisting = false;
        var changed = false;

        // User scope: the top-level object. Created when missing, unless this is only a refresh.
        JsonObject? top;
        switch (root[key])
        {
            case null:
                top = null;
                break;
            case JsonObject existing:
                top = existing;
                break;
            default:
                return Rejected(ConfigOutcome.InvalidFile);
        }

        if (top is null)
        {
            if (!updateOnly)
            {
                var created = new JsonObject();
                root[key] = created;
                slots.Add((key, created));
            }
        }
        else
        {
            slots.Add((key, top));
        }

        // Claude Code also keeps servers per project; only the ones that already hold "doorman" are updated.
        if (tool == AiClientKind.ClaudeCode && root["projects"] is JsonObject projects)
        {
            foreach (var project in projects)
            {
                if (project.Value is JsonObject projectObject
                    && projectObject["mcpServers"] is JsonObject servers
                    && servers[ClientConfigEntries.ServerName] is not null)
                {
                    slots.Add(($"projects[\"{project.Key}\"].mcpServers", servers));
                }
            }
        }

        foreach (var (label, servers) in slots)
        {
            var current = servers[ClientConfigEntries.ServerName];
            if (current is null && updateOnly)
            {
                continue;
            }

            if (current is not null)
            {
                anyExisting = true;
            }

            if (current is not null && JsonNode.DeepEquals(current, entry))
            {
                continue;
            }

            changed = true;
            diff.AppendLine("@@ " + label + "." + ClientConfigEntries.ServerName);
            if (current is not null)
            {
                AppendLines(diff, "- ", ClientConfigEntries.MaskedJson(current));
            }

            AppendLines(diff, "+ ", ClientConfigEntries.MaskedJson(entry));
            servers[ClientConfigEntries.ServerName] = entry.DeepClone();
        }

        if (updateOnly && !anyExisting)
        {
            return Rejected(ConfigOutcome.NoEntry);
        }

        if (!changed)
        {
            return new FilePlan(ConfigOutcome.AlreadyUpToDate, anyExisting, null, "");
        }

        var bytes = SerializeJson(root, text, hasBom);
        return new FilePlan(ConfigOutcome.Written, anyExisting, bytes, diff.ToString().TrimEnd());
    }

    private static bool HasComments(string text)
    {
        try
        {
            var reader = new Utf8JsonReader(
                Encoding.UTF8.GetBytes(text),
                new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.Comment)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Not valid JSON at all: the parser reports it as such.
        }

        return false;
    }

    /// <summary>Writes the tree with the file's own indentation, line endings, final newline and BOM.</summary>
    private static byte[] SerializeJson(JsonObject root, string? original, bool hasBom)
    {
        var newline = original is not null && original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var indentChar = ' ';
        var indentSize = 2;
        if (original is not null)
        {
            foreach (var line in original.Split('\n'))
            {
                if (line.Length > 0 && line[0] is ' ' or '\t')
                {
                    indentChar = line[0];
                    indentSize = Math.Clamp(line.TakeWhile(c => c == indentChar).Count(), 1, 8);
                    break;
                }
            }
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            IndentCharacter = indentChar,
            IndentSize = indentSize,
            NewLine = newline,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            root.WriteTo(writer);
        }

        var json = Encoding.UTF8.GetString(stream.ToArray());
        if (original is null || original.EndsWith('\n'))
        {
            json += newline;
        }

        var body = Encoding.UTF8.GetBytes(json);
        return hasBom ? [.. Encoding.UTF8.GetPreamble(), .. body] : body;
    }

    private static void AppendLines(StringBuilder builder, string prefix, string text)
    {
        foreach (var line in text.Split('\n'))
        {
            builder.Append(prefix).AppendLine(line.TrimEnd('\r'));
        }
    }

    // ---- TOML (Codex CLI) -------------------------------------------------------------------------------

    private static FilePlan PlanToml(string? text, bool hasBom, int port, string token, bool updateOnly)
    {
        var newline = text is not null && text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = (text ?? "").Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        var scan = TomlTables.Scan(lines);
        if (!scan.Valid)
        {
            return Rejected(ConfigOutcome.InvalidFile);
        }

        if (scan.DoormanDefinedInline)
        {
            return Rejected(ConfigOutcome.UnsupportedFormat);
        }

        // Each "doorman" table runs from its header to the last content line before the next header.
        var ranges = new List<(int Start, int End)>();
        foreach (var header in scan.Headers.Where(h => TomlTables.IsDoormanTable(h.Name)))
        {
            var limit = scan.Headers.Where(h => h.Line > header.Line).Select(h => h.Line).DefaultIfEmpty(lines.Count).Min();
            var end = limit;
            while (end > header.Line + 1 && (lines[end - 1].Trim().Length == 0 || lines[end - 1].TrimStart().StartsWith('#')))
            {
                end--;
            }

            ranges.Add((header.Line, end));
        }

        if (updateOnly && ranges.Count == 0)
        {
            return Rejected(ConfigOutcome.NoEntry);
        }

        var block = ClientConfigEntries.TomlBlock(port, token);
        if (ranges.Count == 1
            && lines.Skip(ranges[0].Start).Take(ranges[0].End - ranges[0].Start).Select(l => l.Trim()).SequenceEqual(block.Select(l => l.Trim())))
        {
            return new FilePlan(ConfigOutcome.AlreadyUpToDate, true, null, "");
        }

        var diff = new StringBuilder("@@ mcp_servers.doorman").AppendLine();
        foreach (var (start, end) in ranges)
        {
            foreach (var line in lines.Skip(start).Take(end - start))
            {
                diff.Append("- ").AppendLine(BearerPattern().Replace(line, "$1" + ClientConfigEntries.TokenPlaceholder));
            }
        }

        foreach (var line in block)
        {
            diff.Append("+ ").AppendLine(BearerPattern().Replace(line, "$1" + ClientConfigEntries.TokenPlaceholder));
        }

        List<string> result;
        if (ranges.Count == 0)
        {
            result = [.. lines];
            while (result.Count > 0 && result[^1].Length == 0)
            {
                result.RemoveAt(result.Count - 1);
            }

            if (result.Count > 0)
            {
                result.Add("");
            }

            result.AddRange(block);
            result.Add("");
        }
        else
        {
            result = [];
            for (var i = 0; i < lines.Count; i++)
            {
                var range = ranges.FirstOrDefault(r => i >= r.Start && i < r.End);
                if (range == default)
                {
                    result.Add(lines[i]);
                }
                else if (i == ranges[0].Start)
                {
                    result.AddRange(block);
                }
            }
        }

        var body = Encoding.UTF8.GetBytes(string.Join(newline, result));
        var bytes = hasBom ? [.. Encoding.UTF8.GetPreamble(), .. body] : body;
        return new FilePlan(ConfigOutcome.Written, ranges.Count > 0, bytes, diff.ToString().TrimEnd());
    }
}

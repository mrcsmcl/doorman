using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Doorman.Core;

namespace Doorman.ClientConfig;

/// <summary>
/// The "doorman" entry each AI tool expects. One place for the shapes, shared by the copy-paste snippets
/// and by the files Doorman writes, so the two cannot drift apart.
/// </summary>
public static class ClientConfigEntries
{
    /// <summary>Key of the Doorman server in every tool's configuration.</summary>
    public const string ServerName = "doorman";

    /// <summary>Stands for the token in snippets and in the change preview.</summary>
    public const string TokenPlaceholder = "<SEU_TOKEN>";

    private static readonly JsonSerializerOptions DisplayOptions = new()
    {
        WriteIndented = true,

        // Keeps characters such as '+' or '<' readable; backslashes are still escaped.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Url(int port) => $"http://127.0.0.1:{port}/mcp";

    /// <summary>True for the tools configured with the JSON shape; false for Codex CLI (TOML).</summary>
    public static bool UsesJson(AiClientKind kind) =>
        kind is AiClientKind.ClaudeCode or AiClientKind.ClaudeDesktop or AiClientKind.Cursor
            or AiClientKind.VsCode or AiClientKind.GeminiCli;

    /// <summary>Name of the object that holds the servers: "servers" for VS Code, "mcpServers" otherwise.</summary>
    public static string ContainerKey(AiClientKind kind) => kind == AiClientKind.VsCode ? "servers" : "mcpServers";

    /// <summary>The "doorman" value for a JSON-configured tool; null for the others.</summary>
    public static JsonObject? JsonEntry(AiClientKind kind, int port, string token, string bridgePath)
    {
        var url = Url(port);
        var bearer = "Bearer " + token;
        return kind switch
        {
            AiClientKind.ClaudeCode => new JsonObject
            {
                ["type"] = "http",
                ["url"] = url,
                ["headers"] = new JsonObject { ["Authorization"] = bearer },
            },
            AiClientKind.ClaudeDesktop => new JsonObject
            {
                ["command"] = bridgePath,
                ["args"] = new JsonArray("--url", url),
                ["env"] = new JsonObject { ["DOORMAN_TOKEN"] = token },
            },
            AiClientKind.Cursor => new JsonObject
            {
                ["url"] = url,
                ["headers"] = new JsonObject { ["Authorization"] = bearer },
            },
            AiClientKind.VsCode => new JsonObject
            {
                ["type"] = "http",
                ["url"] = url,
                ["headers"] = new JsonObject { ["Authorization"] = bearer },
            },
            AiClientKind.GeminiCli => new JsonObject
            {
                ["httpUrl"] = url,
                ["headers"] = new JsonObject { ["Authorization"] = bearer },
            },
            _ => null,
        };
    }

    /// <summary>The Codex CLI table: the lines of "[mcp_servers.doorman]" and its keys, without a trailing blank line.</summary>
    public static IReadOnlyList<string> TomlBlock(int port, string token) =>
    [
        "[mcp_servers.doorman]",
        $"url = \"{Url(port)}\"",
        $"http_headers = {{ Authorization = \"Bearer {token}\" }}",
    ];

    /// <summary>The whole snippet shown to copy by hand, for the tools that have one (not Claude Code).</summary>
    public static string ManualSnippet(AiClientKind kind, int port, string token, string bridgePath)
    {
        if (kind == AiClientKind.CodexCli)
        {
            return string.Join(Environment.NewLine, TomlBlock(port, token));
        }

        var entry = JsonEntry(kind, port, token, bridgePath);
        if (entry is null)
        {
            return $"URL: {Url(port)}" + Environment.NewLine + $"Authorization: Bearer {token}";
        }

        var root = new JsonObject { [ContainerKey(kind)] = new JsonObject { [ServerName] = entry } };
        return root.ToJsonString(DisplayOptions);
    }

    /// <summary>The same entry as indented JSON with the token hidden, for the change preview.</summary>
    internal static string MaskedJson(JsonNode node)
    {
        var copy = node.DeepClone();
        Mask(copy);
        return copy.ToJsonString(DisplayOptions);
    }

    private static void Mask(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToArray())
                {
                    if (obj[key] is JsonValue value && value.TryGetValue<string>(out _))
                    {
                        if (string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase))
                        {
                            obj[key] = "Bearer " + TokenPlaceholder;
                            continue;
                        }

                        if (string.Equals(key, "DOORMAN_TOKEN", StringComparison.OrdinalIgnoreCase))
                        {
                            obj[key] = TokenPlaceholder;
                            continue;
                        }
                    }

                    Mask(obj[key]);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    Mask(item);
                }

                break;
        }
    }
}

using System.Text.Encodings.Web;
using System.Text.Json;
using Doorman.Core;

namespace Doorman.App.Views.Clients;

/// <summary>
/// Ready-to-paste MCP configuration for each kind of AI client (PLAN section 5). Snippets are code,
/// not UI text, so they are built here; only the one-line instructions come from Clients.resw.
/// </summary>
internal static class ClientConfigurations
{
    /// <summary>Shown instead of the token when the configuration is reopened later.</summary>
    public const string TokenPlaceholder = "<SEU_TOKEN>";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,

        // Keeps characters such as '+' or '<' readable; backslashes are still escaped.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Resource key (Clients.resw) of the instruction line for a client kind.</summary>
    public static string HintKey(AiClientKind kind) => "ConfigHint_" + kind;

    public static string Build(AiClientKind kind, int port, string token)
    {
        var url = $"http://127.0.0.1:{port}/mcp";
        var bearer = "Bearer " + token;
        var lineBreak = Environment.NewLine;

        return kind switch
        {
            AiClientKind.ClaudeCode =>
                $"claude mcp add --transport http doorman {url} --header \"Authorization: Bearer {token}\"",

            AiClientKind.ClaudeDesktop => Json(new
            {
                mcpServers = new
                {
                    doorman = new
                    {
                        command = Path.Combine(AppContext.BaseDirectory, "Doorman.Bridge.exe"),
                        args = new[] { "--url", url },
                        env = new { DOORMAN_TOKEN = token },
                    },
                },
            }),

            AiClientKind.Cursor => Json(new
            {
                mcpServers = new
                {
                    doorman = new { url, headers = new { Authorization = bearer } },
                },
            }),

            AiClientKind.VsCode => Json(new
            {
                servers = new
                {
                    doorman = new { type = "http", url, headers = new { Authorization = bearer } },
                },
            }),

            AiClientKind.GeminiCli => Json(new
            {
                mcpServers = new
                {
                    doorman = new { httpUrl = url, headers = new { Authorization = bearer } },
                },
            }),

            AiClientKind.CodexCli =>
                "[mcp_servers.doorman]" + lineBreak +
                $"url = \"{url}\"" + lineBreak +
                "bearer_token_env_var = \"DOORMAN_TOKEN\"",

            _ => $"URL: {url}" + lineBreak + $"Authorization: Bearer {token}",
        };
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);
}

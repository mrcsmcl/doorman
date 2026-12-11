using Doorman.ClientConfig;
using Doorman.Core;

namespace Doorman.App.Views.Clients;

/// <summary>
/// Ready-to-paste MCP configuration for each kind of AI client (PLAN section 5). The entries come from
/// <see cref="ClientConfigEntries"/>, the same ones written to the files; only the instructions come from Clients.resw.
/// </summary>
internal static class ClientConfigurations
{
    /// <summary>Shown instead of the token when the configuration is reopened later.</summary>
    public const string TokenPlaceholder = ClientConfigEntries.TokenPlaceholder;

    /// <summary>Resource key (Clients.resw) of the instruction line for a client kind.</summary>
    public static string HintKey(AiClientKind kind) => "ConfigHint_" + kind;

    public static string Build(AiClientKind kind, int port, string token) => kind switch
    {
        AiClientKind.ClaudeCode =>
            $"claude mcp add --transport http doorman {ClientConfigEntries.Url(port)} --header \"Authorization: Bearer {token}\"",
        _ => ClientConfigEntries.ManualSnippet(kind, port, token, Path.Combine(AppContext.BaseDirectory, "Doorman.Bridge.exe")),
    };
}

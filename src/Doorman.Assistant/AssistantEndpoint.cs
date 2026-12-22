using Doorman.Core;

namespace Doorman.Assistant;

/// <summary>
/// Checked address of the provider. HTTPS only, except on this computer; no user, query or fragment in the address.
/// </summary>
public sealed class AssistantEndpoint
{
    private const string AnthropicOrigin = "https://api.anthropic.com";
    private const string OpenAiOrigin = "https://api.openai.com";

    private AssistantEndpoint(AssistantProvider provider, Uri baseAddress)
    {
        Provider = provider;
        Origin = baseAddress.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        IsLocal = baseAddress.IsLoopback;

        var path = baseAddress.AbsolutePath.TrimEnd('/');
        if (provider == AssistantProvider.Anthropic)
        {
            RequestUri = new Uri(Origin + (path.EndsWith("/v1", StringComparison.Ordinal) ? path : path + "/v1") + "/messages");
        }
        else
        {
            if (path.Length == 0)
            {
                path = IsAzure(baseAddress) ? "/openai/v1" : "/v1";
            }

            RequestUri = new Uri(Origin + path + "/chat/completions");
        }

        UsesCompletionTokens = provider == AssistantProvider.OpenAiCompatible && (Origin == OpenAiOrigin || IsAzure(baseAddress));
    }

    public AssistantProvider Provider { get; }

    /// <summary>Scheme, host and port: who receives the text and the key.</summary>
    public string Origin { get; }

    /// <summary>True for a server on this computer: HTTP is accepted and the key is optional.</summary>
    public bool IsLocal { get; }

    internal Uri RequestUri { get; }

    internal bool IsAnthropicApi => Provider == AssistantProvider.Anthropic && Origin == AnthropicOrigin;

    /// <summary>OpenAI and Azure replaced max_tokens; the other servers still use it.</summary>
    internal bool UsesCompletionTokens { get; }

    /// <summary>Address used when the setting is empty.</summary>
    public static string DefaultAddress(AssistantProvider provider) =>
        provider == AssistantProvider.Anthropic ? AnthropicOrigin : OpenAiOrigin + "/v1";

    /// <summary>Null when <paramref name="address"/> is not acceptable. Empty means <see cref="DefaultAddress"/>.</summary>
    public static AssistantEndpoint? TryCreate(AssistantProvider provider, string? address)
    {
        var text = string.IsNullOrWhiteSpace(address) ? DefaultAddress(provider) : address.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            return null;
        }

        return new AssistantEndpoint(provider, uri);
    }

    private static bool IsAzure(Uri address) =>
        address.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase);
}

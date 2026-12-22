using Doorman.Core;

namespace Doorman.Assistant;

/// <summary>Known models: suggestions for the settings screen, request options and prices.</summary>
public static class AssistantModels
{
    public const string DefaultMain = "claude-sonnet-5-5";
    public const string DefaultFast = "claude-haiku-5-5";

    /// <summary>Prompts above this many tokens use the second price of the models that have one.</summary>
    private const int LongPromptTokens = 100_000;

    /// <summary>US dollars per million tokens on the Anthropic API (December 2026).</summary>
    private static readonly Dictionary<string, Price> Prices = new(StringComparer.Ordinal)
    {
        ["claude-opus-5-6"] = new(4m, 20m),
        ["claude-opus-5-5"] = new(4m, 20m),
        ["claude-sonnet-5-6"] = new(2m, 10m),
        ["claude-sonnet-5-5"] = new(2m, 10m),
        ["claude-haiku-5-5"] = new(0.10m, 0.50m, 0.50m, 2.50m),
    };

    /// <summary>Names to offer; any other text is accepted. Empty for servers whose models Doorman cannot know.</summary>
    public static IReadOnlyList<string> SuggestionsFor(AssistantProvider provider) =>
        provider == AssistantProvider.Anthropic ? [.. Prices.Keys] : [];

    /// <summary>Models known to accept the effort option. Others would refuse the whole request.</summary>
    internal static bool AcceptsEffort(string model) => Prices.ContainsKey(model);

    /// <summary>Null when the price is not known: another model, or a server that is not Anthropic's own.</summary>
    internal static decimal? EstimateCost(AssistantEndpoint endpoint, string model, TokenUsage? usage)
    {
        if (usage is null || !endpoint.IsAnthropicApi || !Prices.TryGetValue(model, out var price))
        {
            return null;
        }

        var isLong = usage.InputTokens > LongPromptTokens;
        var input = isLong ? price.LongInput ?? price.Input : price.Input;
        var output = isLong ? price.LongOutput ?? price.Output : price.Output;
        return ((usage.InputTokens * input) + (usage.OutputTokens * output)) / 1_000_000m;
    }

    private sealed record Price(decimal Input, decimal Output, decimal? LongInput = null, decimal? LongOutput = null);
}

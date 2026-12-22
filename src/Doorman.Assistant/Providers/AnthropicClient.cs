using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Doorman.Core;

namespace Doorman.Assistant;

/// <summary>Anthropic Messages API.</summary>
internal sealed class AnthropicClient(HttpClient http) : IAssistantProviderClient
{
    private const string ApiVersion = "2026-10-21";

    public AssistantProvider Provider => AssistantProvider.Anthropic;

    public async IAsyncEnumerable<CompletionEvent> StreamAsync(
        CompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // No sampling options: this version of the API refuses them. Thinking is left to the model and counts in max_tokens.
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["max_tokens"] = request.MaxTokens,
            ["system"] = request.SystemText,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = request.UserText }),
            ["stream"] = true,
        };
        if (request.LowEffort && AssistantModels.AcceptsEffort(request.Model))
        {
            body["output_config"] = new JsonObject { ["effort"] = "low" };
        }

        long? inputTokens = null;
        long? outputTokens = null;
        string? stopReason = null;
        var events = ProviderHttp.PostAsync(http, request.Endpoint.RequestUri, body, AddHeaders, MapError, cancellationToken);
        await foreach (var data in events.ConfigureAwait(false))
        {
            JsonElement? message = ProviderHttp.ParseEvent(data);
            var text = "";
            switch (message.Text("type"))
            {
                case "message_start":
                    var usage = message.Child("message").Child("usage");

                    // Doorman does not use the cache. If the server did anyway, the price is not the one we know.
                    inputTokens = usage.Number("cache_read_input_tokens") is > 0 || usage.Number("cache_creation_input_tokens") is > 0
                        ? null
                        : usage.Number("input_tokens");
                    break;

                case "content_block_delta":
                    var delta = message.Child("delta");
                    text = delta.Text("type") == "text_delta" ? delta.Text("text") ?? "" : "";
                    break;

                case "message_delta":
                    stopReason = message.Child("delta").Text("stop_reason") ?? stopReason;
                    outputTokens = message.Child("usage").Number("output_tokens") ?? outputTokens;
                    break;

                case "message_stop":
                    if (stopReason == "refusal")
                    {
                        throw new AssistantException(AssistantError.Refused);
                    }

                    yield return new CompletionEvent(
                        IsEnd: true,
                        IsTruncated: stopReason is "max_tokens" or "model_context_window_exceeded",
                        Usage: inputTokens is { } input && outputTokens is { } output ? new TokenUsage(input, output) : null);
                    yield break;

                case "error":
                    throw new AssistantException(FromType(message.Child("error")) ?? AssistantError.ServerError);
            }

            // Also without text (thinking, ping): it tells that the server is still there.
            yield return new CompletionEvent(text);
        }

        void AddHeaders(HttpRequestMessage message)
        {
            message.Headers.Add("anthropic-version", ApiVersion);
            if (request.Key is not null)
            {
                message.Headers.Add("x-api-key", request.Key);
            }
        }
    }

    internal static AssistantError MapError(HttpStatusCode status, JsonElement? body) =>
        FromType(body.Child("error")) ?? (int)status switch
        {
            401 or 403 => AssistantError.InvalidKey,
            402 => AssistantError.NoCredit,
            404 => AssistantError.ModelNotFound,
            408 or 504 => AssistantError.Timeout,
            413 => AssistantError.TooLarge,
            429 => AssistantError.RateLimited,
            503 or 529 => AssistantError.Overloaded,
            >= 500 => AssistantError.ServerError,
            >= 400 => AssistantError.RequestRejected,
            _ => AssistantError.InvalidResponse,
        };

    private static AssistantError? FromType(JsonElement? error) => error.Text("type") switch
    {
        "authentication_error" or "permission_error" => AssistantError.InvalidKey,
        "billing_error" => AssistantError.NoCredit,
        "rate_limit_error" => error.Child("details").Text("error_code") == "enforced_spend_limit_reached"
            ? AssistantError.NoCredit
            : AssistantError.RateLimited,
        "not_found_error" => AssistantError.ModelNotFound,
        "request_too_large" => AssistantError.TooLarge,
        "invalid_request_error" => AssistantError.RequestRejected,
        "timeout_error" => AssistantError.Timeout,
        "overloaded_error" => AssistantError.Overloaded,
        "api_error" => AssistantError.ServerError,
        _ => null,
    };
}

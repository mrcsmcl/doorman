using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Doorman.Core;

namespace Doorman.Assistant;

/// <summary>The chat completions API of OpenAI, also spoken by Azure, Ollama, LM Studio and others.</summary>
internal sealed class OpenAiCompatibleClient(HttpClient http) : IAssistantProviderClient
{
    private const string EndMarker = "[DONE]";

    public AssistantProvider Provider => AssistantProvider.OpenAiCompatible;

    public async IAsyncEnumerable<CompletionEvent> StreamAsync(
        CompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["model"] = request.Model,
            [request.Endpoint.UsesCompletionTokens ? "max_completion_tokens" : "max_tokens"] = request.MaxTokens,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = request.SystemText },
                new JsonObject { ["role"] = "user", ["content"] = request.UserText }),
            ["stream"] = true,
        };

        string? finishReason = null;
        var events = ProviderHttp.PostAsync(http, request.Endpoint.RequestUri, body, AddHeaders, MapError, cancellationToken);
        await foreach (var data in events.ConfigureAwait(false))
        {
            if (data == EndMarker)
            {
                yield return End();
                yield break;
            }

            JsonElement? message = ProviderHttp.ParseEvent(data);
            if (message.Child("error") is { } error)
            {
                throw new AssistantException(FromCode(error) ?? AssistantError.ServerError);
            }

            // Some servers send events without choices (usage, content filters).
            JsonElement? choice = message is { } root && root.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
                    ? choices[0]
                    : null;
            finishReason = choice.Text("finish_reason") ?? finishReason;
            var delta = choice.Child("delta");
            if (delta.Text("refusal") is { Length: > 0 } || finishReason == "content_filter")
            {
                throw new AssistantException(AssistantError.Refused);
            }

            yield return new CompletionEvent(delta.Text("content") ?? "");
        }

        // A few servers close without the marker. The finish reason already says the answer is whole.
        if (finishReason is not null)
        {
            yield return End();
        }

        CompletionEvent End() => new(IsEnd: true, IsTruncated: finishReason == "length");

        void AddHeaders(HttpRequestMessage message)
        {
            if (request.Key is not null)
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.Key);
            }
        }
    }

    internal static AssistantError MapError(HttpStatusCode status, JsonElement? body) =>
        FromCode(body.Child("error")) ?? (int)status switch
        {
            401 or 403 => AssistantError.InvalidKey,
            402 => AssistantError.NoCredit,
            404 => AssistantError.ModelNotFound,
            408 or 504 => AssistantError.Timeout,
            413 => AssistantError.TooLarge,
            429 => AssistantError.RateLimited,
            503 => AssistantError.Overloaded,
            >= 500 => AssistantError.ServerError,
            >= 400 => AssistantError.RequestRejected,
            _ => AssistantError.InvalidResponse,
        };

    private static AssistantError? FromCode(JsonElement? error) => (error.Text("code") ?? error.Text("type")) switch
    {
        "invalid_api_key" => AssistantError.InvalidKey,
        "insufficient_quota" => AssistantError.NoCredit,
        "rate_limit_exceeded" => AssistantError.RateLimited,
        "model_not_found" or "DeploymentNotFound" => AssistantError.ModelNotFound,
        "context_length_exceeded" => AssistantError.TooLarge,
        "content_filter" => AssistantError.Refused,
        _ => null,
    };
}

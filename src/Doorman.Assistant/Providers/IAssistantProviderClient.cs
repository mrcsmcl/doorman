using Doorman.Core;

namespace Doorman.Assistant;

/// <summary>One completion. A class, not a record: its text form must not show the key.</summary>
internal sealed class CompletionRequest
{
    public required AssistantEndpoint Endpoint { get; init; }
    public string? Key { get; init; }
    public required string Model { get; init; }
    public required string SystemText { get; init; }
    public required string UserText { get; init; }
    public required int MaxTokens { get; init; }

    /// <summary>Asks for little thinking, from the models that accept it.</summary>
    public bool LowEffort { get; init; }
}

internal sealed record TokenUsage(long InputTokens, long OutputTokens);

/// <summary>A piece of the answer, a sign of life without text, or the end.</summary>
/// <param name="Text">New text; empty for the other kinds.</param>
/// <param name="IsEnd">The provider said the answer is complete.</param>
/// <param name="IsTruncated">On the end: stopped at the size limit.</param>
/// <param name="Usage">On the end: billed tokens, when the provider reports them.</param>
internal sealed record CompletionEvent(string Text = "", bool IsEnd = false, bool IsTruncated = false, TokenUsage? Usage = null);

/// <summary>
/// Speaks one provider's API. Makes a single attempt, never retries and never puts the provider's messages in an
/// exception. Failures are <see cref="AssistantException"/>; cancellation is <see cref="OperationCanceledException"/>.
/// </summary>
internal interface IAssistantProviderClient
{
    AssistantProvider Provider { get; }

    /// <summary>Streams the answer. A sequence that finishes without <see cref="CompletionEvent.IsEnd"/> was cut.</summary>
    IAsyncEnumerable<CompletionEvent> StreamAsync(CompletionRequest request, CancellationToken cancellationToken);
}

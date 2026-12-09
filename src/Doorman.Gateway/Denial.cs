namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>A pipeline step that ended the request. Converted to a <see cref="GatewayResult{T}"/> failure.</summary>
/// <param name="Outcome">Outcome reported to the AI and the history.</param>
/// <param name="Reason">Why the request ended.</param>
/// <param name="Message">English message for the AI.</param>
/// <param name="Detail">Non-sensitive detail (permission name, object name).</param>
/// <param name="DatabaseMessage">Database error text, stored encrypted in the history only.</param>
internal sealed record Denial(
    RequestOutcome Outcome,
    BlockReason Reason,
    string Message,
    string? Detail = null,
    string? DatabaseMessage = null);

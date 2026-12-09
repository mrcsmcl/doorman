using Doorman.Core;

namespace Doorman.Mcp;

/// <summary>
/// Who made one HTTP request, stored in <c>HttpContext.Items</c> by the authentication middleware.
/// <see cref="Client"/> is null for anonymous requests, which are accepted only when tokens are not required.
/// </summary>
internal sealed record RequestCaller(AiClient? Client)
{
    /// <summary>Key under which the caller is stored in <c>HttpContext.Items</c>.</summary>
    internal const string ItemKey = "Doorman.Mcp.Caller";
}

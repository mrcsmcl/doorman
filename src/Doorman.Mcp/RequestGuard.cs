using Microsoft.Extensions.Primitives;

namespace Doorman.Mcp;

/// <summary>DNS rebinding protection (docs/PLAN.md section 5).</summary>
internal static class RequestGuard
{
    /// <summary>
    /// True when the request has no Origin header (non-browser clients), or its single Origin value is exactly
    /// one of the loopback origins for <paramref name="port"/>.
    /// </summary>
    internal static bool IsOriginAllowed(StringValues origin, int port)
    {
        if (origin.Count == 0)
        {
            return true;
        }

        if (origin.Count != 1)
        {
            return false;
        }

        var value = origin[0];
        return string.Equals(value, $"http://127.0.0.1:{port}", StringComparison.Ordinal)
            || string.Equals(value, $"http://localhost:{port}", StringComparison.Ordinal)
            || string.Equals(value, $"http://[::1]:{port}", StringComparison.Ordinal);
    }
}

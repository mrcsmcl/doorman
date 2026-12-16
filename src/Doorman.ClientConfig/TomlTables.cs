using System.Text.RegularExpressions;

namespace Doorman.ClientConfig;

/// <summary>
/// Just enough TOML to replace one table in Codex's config.toml without a TOML library: a line scanner that
/// finds table headers (ignoring multi-line strings and arrays) and rejects files it cannot make sense of.
/// </summary>
internal static partial class TomlTables
{
    internal sealed record Header(int Line, string Name);

    internal sealed record ScanResult(bool Valid, IReadOnlyList<Header> Headers, bool DoormanDefinedInline);

    [GeneratedRegex(@"^\[\[?([^\[\]]+)\]\]?\s*(#.*)?$")]
    private static partial Regex HeaderPattern();

    [GeneratedRegex(@"^[""']?doorman[""']?\s*(\.|$)")]
    private static partial Regex DoormanKey();

    public static string NormalizeName(string name) =>
        new(name.Where(c => c is not ('"' or '\'') && !char.IsWhiteSpace(c)).ToArray());

    public static bool IsDoormanTable(string name) =>
        name == "mcp_servers.doorman" || name.StartsWith("mcp_servers.doorman.", StringComparison.Ordinal);

    public static ScanResult Scan(IReadOnlyList<string> lines)
    {
        var headers = new List<Header>();
        var table = "";
        var inline = false;
        var state = new ValueState();

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (state.Continues)
            {
                if (!state.Scan(line))
                {
                    return new ScanResult(false, headers, inline);
                }

                continue;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            if (trimmed[0] == '[')
            {
                var match = HeaderPattern().Match(trimmed);
                if (!match.Success)
                {
                    return new ScanResult(false, headers, inline);
                }

                table = NormalizeName(match.Groups[1].Value);
                headers.Add(new Header(i, table));
                continue;
            }

            var equals = FindKeyEnd(trimmed);
            if (equals <= 0)
            {
                return new ScanResult(false, headers, inline);
            }

            var key = trimmed[..equals].Trim();
            if (key.Length == 0)
            {
                return new ScanResult(false, headers, inline);
            }

            if ((table == "mcp_servers" && DoormanKey().IsMatch(key))
                || (table == "" && NormalizeName(key).StartsWith("mcp_servers.doorman", StringComparison.Ordinal)))
            {
                inline = true;
            }

            if (!state.Scan(trimmed[(equals + 1)..]))
            {
                return new ScanResult(false, headers, inline);
            }
        }

        return new ScanResult(!state.Continues, headers, inline);
    }

    /// <summary>Index of the first '=' outside quotes, or -1.</summary>
    private static int FindKeyEnd(string text)
    {
        char? quote = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote is { } q)
            {
                if (c == q)
                {
                    quote = null;
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '=')
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Tracks strings and brackets of a value that may span lines.</summary>
    private sealed class ValueState
    {
        private string? _multiline;
        private int _depth;

        public bool Continues => _multiline is not null || _depth > 0;

        /// <summary>Consumes one line (or the part after '='); false when a single-line string never closes.</summary>
        public bool Scan(string text)
        {
            var i = 0;
            while (i < text.Length)
            {
                if (_multiline is { } delimiter)
                {
                    var end = text.IndexOf(delimiter, i, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        return true;
                    }

                    i = end + 3;
                    _multiline = null;
                    continue;
                }

                var c = text[i];
                if (c == '#')
                {
                    return true;
                }

                if (c is '"' or '\'')
                {
                    var triple = new string(c, 3);
                    if (string.CompareOrdinal(text, i, triple, 0, 3) == 0)
                    {
                        _multiline = triple;
                        i += 3;
                        continue;
                    }

                    var close = i + 1;
                    while (close < text.Length && text[close] != c)
                    {
                        close += c == '"' && text[close] == '\\' ? 2 : 1;
                    }

                    if (close >= text.Length)
                    {
                        return false;
                    }

                    i = close + 1;
                    continue;
                }

                if (c is '[' or '{')
                {
                    _depth++;
                }
                else if (c is ']' or '}')
                {
                    _depth--;
                    if (_depth < 0)
                    {
                        return false;
                    }
                }

                i++;
            }

            return true;
        }
    }
}

namespace Doorman.Gateway;

/// <summary>Case-insensitive matching where '*' matches any sequence of characters (including none).</summary>
internal static class WildcardMatcher
{
    /// <summary>True when the whole <paramref name="text"/> matches <paramref name="pattern"/>.</summary>
    public static bool IsMatch(string pattern, string text)
    {
        var p = 0;
        var t = 0;
        var star = -1;
        var mark = 0;

        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (p < pattern.Length && char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t]))
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    /// <summary>
    /// Matches a dotted pattern ("TABLE" or "SCHEMA.TABLE") against the last parts of a dotted name.
    /// A pattern with more parts than the name never matches.
    /// </summary>
    public static bool MatchesTail(string pattern, IReadOnlyList<string> nameParts)
    {
        var patternParts = pattern.Split('.');
        if (patternParts.Length > nameParts.Count)
        {
            return false;
        }

        for (var i = 0; i < patternParts.Length; i++)
        {
            var patternPart = patternParts[patternParts.Length - 1 - i];
            var namePart = nameParts[nameParts.Count - 1 - i];
            if (!IsMatch(patternPart, namePart))
            {
                return false;
            }
        }

        return true;
    }
}

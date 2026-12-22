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
    /// </summary>
    /// <param name="unknownMatches">
    /// What a part the name does not have ("TABLE", or "DB..TABLE" for the schema) does: true matches the pattern's part,
    /// since it could be that one; false matches only a "*".
    /// </param>
    public static bool MatchesTail(string pattern, IReadOnlyList<string> nameParts, bool unknownMatches = false)
    {
        var patternParts = pattern.Split('.');
        for (var i = 0; i < patternParts.Length; i++)
        {
            var patternPart = patternParts[patternParts.Length - 1 - i];
            var namePart = i < nameParts.Count ? nameParts[nameParts.Count - 1 - i] : string.Empty;
            if (namePart.Length == 0 && i > 0)
            {
                if (!unknownMatches && !IsMatch(patternPart, string.Empty))
                {
                    return false;
                }

                continue;
            }

            if (i >= nameParts.Count || !IsMatch(patternPart, namePart))
            {
                return false;
            }
        }

        return true;
    }
}

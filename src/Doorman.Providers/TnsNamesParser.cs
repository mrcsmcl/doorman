using System.Text;
using System.Text.RegularExpressions;

namespace Doorman.Providers;

/// <summary>One "(NAME=value)" or "(NAME=(child)(child))" node of a TNS descriptor.</summary>
internal sealed record TnsNode(string Name, string? Value, IReadOnlyList<TnsNode> Children)
{
    /// <summary>Canonical single-line text: no whitespace around names, values and parentheses.</summary>
    public string ToDescriptor()
    {
        var builder = new StringBuilder();
        Append(builder);
        return builder.ToString();
    }

    public IEnumerable<TnsNode> Descendants()
    {
        foreach (var child in Children)
        {
            yield return child;
            foreach (var inner in child.Descendants())
            {
                yield return inner;
            }
        }
    }

    public string? ChildValue(string name) =>
        Children.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

    private void Append(StringBuilder builder)
    {
        builder.Append('(').Append(Name).Append('=');
        if (Value is not null)
        {
            builder.Append(Value);
        }

        foreach (var child in Children)
        {
            child.Append(builder);
        }

        builder.Append(')');
    }
}

/// <summary>An item of a tnsnames.ora: a definition ("A, B = (...)") or an "IFILE = path" line.</summary>
internal sealed record TnsItem(IReadOnlyList<string> Aliases, TnsNode? Descriptor, string? IncludePath);

internal sealed record TnsParseResult(IReadOnlyList<TnsItem> Items, int Skipped);

/// <summary>
/// Reads the text of a tnsnames.ora: comments, "A, B = (...)" with several aliases, descriptors on one line or
/// spread over many, and IFILE lines. A definition that does not parse is skipped and counted, and reading
/// resumes at the next line that starts at column 0 with "NAME =", so one broken entry does not hide the rest.
/// </summary>
internal sealed class TnsNamesParser
{
    private static readonly Regex NewDefinition = new(
        @"\G[A-Za-z0-9_.$\-]+([ \t]*,[ \t]*[A-Za-z0-9_.$\-]+)*[ \t]*=",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ValidAlias = new(
        @"^[A-Za-z0-9_.$\-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string _text;
    private int _pos;
    private int _resume;

    private TnsNamesParser(string text) => _text = text;

    public static TnsParseResult Parse(string content)
    {
        var parser = new TnsNamesParser(StripComments(content));
        return parser.ParseItems();
    }

    /// <summary>Parses one descriptor "(DESCRIPTION=...)" typed or pasted by a person (may span lines).</summary>
    public static TnsNode? ParseDescriptor(string text)
    {
        var parser = new TnsNamesParser(StripComments(text).Trim());
        if (parser._text.Length == 0 || parser._text[0] != '(')
        {
            return null;
        }

        var node = parser.ParseGroup();
        return node is not null && parser._text[parser._pos..].Trim().Length == 0 ? node : null;
    }

    private static string StripComments(string content)
    {
        var builder = new StringBuilder(content.Length);
        foreach (var rawLine in content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var hash = rawLine.IndexOf('#');
            builder.Append(hash >= 0 ? rawLine[..hash] : rawLine).Append('\n');
        }

        return builder.ToString();
    }

    private TnsParseResult ParseItems()
    {
        var items = new List<TnsItem>();
        var skipped = 0;
        _pos = 0;
        while (true)
        {
            SkipWhitespace();
            if (_pos >= _text.Length)
            {
                break;
            }

            var names = ReadNames(out var foundEquals);
            if (!foundEquals)
            {
                // Garbage line: drop it.
                skipped++;
                _pos = NextLineStart(Math.Max(_pos, 0));
                continue;
            }

            SkipWhitespace();
            var aliases = names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (_pos < _text.Length && _text[_pos] == '(')
            {
                var node = ParseGroup();
                if (node is null)
                {
                    skipped++;
                    _pos = _resume;
                }
                else if (aliases.Length > 0 && aliases.All(a => ValidAlias.IsMatch(a)))
                {
                    items.Add(new TnsItem(aliases, node, null));
                }
                else
                {
                    skipped++;
                }

                continue;
            }

            var lineEnd = _text.IndexOf('\n', _pos);
            if (lineEnd < 0)
            {
                lineEnd = _text.Length;
            }

            var value = _text[_pos..lineEnd].Trim().Trim('"', '\'');
            _pos = lineEnd;
            if (aliases.Length == 1 && aliases[0].Equals("IFILE", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
            {
                items.Add(new TnsItem([], null, value));
            }
            else
            {
                skipped++;
            }
        }

        return new TnsParseResult(items, skipped);
    }

    /// <summary>Reads "A, B" up to the "=". Stops without consuming a line that has no "=".</summary>
    private string ReadNames(out bool foundEquals)
    {
        var builder = new StringBuilder();
        foundEquals = false;
        while (_pos < _text.Length)
        {
            var c = _text[_pos];
            if (c == '=')
            {
                _pos++;
                foundEquals = true;
                break;
            }

            if (c is '(' or ')')
            {
                break;
            }

            if (c == '\n')
            {
                // A name list may continue on the next line after a comma.
                if (builder.ToString().TrimEnd().EndsWith(','))
                {
                    builder.Append(' ');
                    _pos++;
                    continue;
                }

                break;
            }

            builder.Append(c);
            _pos++;
        }

        return builder.ToString();
    }

    /// <summary>Parses "(NAME=value)" or "(NAME=(..)(..))" at the cursor. Null when malformed; <c>_resume</c> then tells where to go on.</summary>
    private TnsNode? ParseGroup()
    {
        _pos++; // '('
        var nameStart = _pos;
        while (_pos < _text.Length && _text[_pos] is not ('=' or '(' or ')'))
        {
            if (_text[_pos] == '\n' && StartsNewDefinition(_pos + 1))
            {
                return Fail(_pos + 1);
            }

            _pos++;
        }

        if (_pos >= _text.Length || _text[_pos] != '=')
        {
            return Fail(NextLineStart(nameStart));
        }

        var name = _text[nameStart.._pos].Trim();
        _pos++; // '='
        if (!SkipWhitespaceInGroup())
        {
            return null;
        }

        if (_pos >= _text.Length)
        {
            return Fail(_text.Length);
        }

        if (_text[_pos] == '(')
        {
            var children = new List<TnsNode>();
            while (true)
            {
                if (!SkipWhitespaceInGroup())
                {
                    return null;
                }

                if (_pos >= _text.Length)
                {
                    return Fail(_text.Length);
                }

                if (_text[_pos] == '(')
                {
                    var child = ParseGroup();
                    if (child is null)
                    {
                        return null;
                    }

                    children.Add(child);
                }
                else if (_text[_pos] == ')')
                {
                    _pos++;
                    return new TnsNode(name, null, children);
                }
                else
                {
                    return Fail(NextLineStart(_pos));
                }
            }
        }

        var valueStart = _pos;
        while (_pos < _text.Length && _text[_pos] != ')')
        {
            if (_text[_pos] == '(')
            {
                return Fail(NextLineStart(_pos));
            }

            if (_text[_pos] == '\n' && StartsNewDefinition(_pos + 1))
            {
                return Fail(_pos + 1);
            }

            _pos++;
        }

        if (_pos >= _text.Length)
        {
            return Fail(_text.Length);
        }

        var value = _text[valueStart.._pos].Trim();
        _pos++; // ')'
        return new TnsNode(name, value, []);
    }

    private TnsNode? Fail(int resume)
    {
        _resume = resume;
        return null;
    }

    /// <summary>Skips whitespace; false (and <c>_resume</c> set) when a new top-level definition starts, so the group is broken.</summary>
    private bool SkipWhitespaceInGroup()
    {
        while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos]))
        {
            if (_text[_pos] == '\n' && StartsNewDefinition(_pos + 1))
            {
                _resume = _pos + 1;
                return false;
            }

            _pos++;
        }

        return true;
    }

    private bool StartsNewDefinition(int lineStart) =>
        lineStart < _text.Length && NewDefinition.Match(_text, lineStart).Success;

    private void SkipWhitespace()
    {
        while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos]))
        {
            _pos++;
        }
    }

    private int NextLineStart(int from)
    {
        var newline = _text.IndexOf('\n', Math.Min(from, _text.Length));
        return newline < 0 ? _text.Length : newline + 1;
    }
}

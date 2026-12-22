using Doorman.Core;

namespace Doorman.SqlAnalysis.Completion;

/// <summary>
/// The words of one dialect and how it writes names. A new engine is one more file like SqlVocabulary.Oracle.cs and one more
/// line in <see cref="For"/>; an engine without a vocabulary gets no suggestions and no marks.
/// </summary>
internal sealed partial class SqlVocabulary
{
    private readonly HashSet<string> _reserved;
    private readonly HashSet<string> _words;
    private readonly Func<string, bool> _isPlainName;

    private SqlVocabulary(
        string keywords, string functions, string reserved, char openQuote, char closeQuote, string nameQuotes, Func<string, bool> isPlainName)
    {
        // Words that start most statements and clauses come first in the lists of the dialects: that is the order offered.
        Keywords = Words(keywords);
        Functions = Words(functions);
        _reserved = new HashSet<string>(Words(reserved), StringComparer.OrdinalIgnoreCase);
        _words = new HashSet<string>(Keywords.Concat(Functions), StringComparer.OrdinalIgnoreCase);
        OpenQuote = openQuote;
        CloseQuote = closeQuote;
        NameQuotes = nameQuotes;
        _isPlainName = isPlainName;
    }

    public IReadOnlyList<string> Keywords { get; }

    public IReadOnlyList<string> Functions { get; }

    public char OpenQuote { get; }

    public char CloseQuote { get; }

    /// <summary>Every character that may open a quoted name.</summary>
    public string NameQuotes { get; }

    /// <summary>Null when the engine has no vocabulary.</summary>
    public static SqlVocabulary? For(DatabaseKind kind) => kind switch
    {
        DatabaseKind.Oracle => Oracle,
        DatabaseKind.SqlServer => SqlServer,
        DatabaseKind.PostgreSql => PostgreSql,
        DatabaseKind.MySql => MySql,
        _ => null,
    };

    public bool IsNameQuote(char c) => NameQuotes.Contains(c, StringComparison.Ordinal);

    /// <summary>True for a keyword or built-in function of the dialect.</summary>
    public bool IsWord(string name) => _words.Contains(name);

    /// <summary>True when the word cannot be a name without quotes.</summary>
    public bool IsReserved(string name) => _reserved.Contains(name);

    /// <summary>The name as it must be written: as it is when the dialect reads it back unchanged, quoted otherwise.</summary>
    public string Write(string name, bool alwaysQuote = false) =>
        !alwaysQuote && _isPlainName(name) && !_reserved.Contains(name)
            ? name
            : OpenQuote + name.Replace(CloseQuote.ToString(), new string(CloseQuote, 2), StringComparison.Ordinal) + CloseQuote;

    private static string[] Words(string text) =>
        text.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}

using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>Where one statement sits in the text: [<see cref="Start"/>, <see cref="End"/>), trimmed of blanks.</summary>
public readonly record struct StatementSpan(int Start, int Length)
{
    public int End => Start + Length;
}

/// <summary>What the Console runs: <see cref="Text"/>, found at <see cref="Offset"/> of the editor text.</summary>
public sealed record RunTarget(string Text, int Offset);

/// <summary>A place in the editor text, both 1-based.</summary>
public readonly record struct TextPosition(int Line, int Column);

/// <summary>
/// Finds statements in editor text with the analyzer's own splitter (';', Oracle '/' lines and blocks, SQL Server GO
/// batches), so "the statement under the cursor" is exactly a statement the analyzer would see. The spans are in the
/// same order as <see cref="SqlAnalyzer"/>'s statements and start where their text starts. Text the tokenizer cannot
/// read yet (an open quote while typing) yields no spans; nothing here throws for bad input.
/// </summary>
public static class StatementLocator
{
    /// <summary>The statements of <paramref name="sql"/>, empty ones skipped. Empty when the text cannot be split.</summary>
    public static IReadOnlyList<StatementSpan> Split(string sql, DatabaseKind dialect)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (dialect is not (DatabaseKind.Oracle or DatabaseKind.SqlServer or DatabaseKind.PostgreSql or DatabaseKind.MySql))
        {
            return [];
        }

        try
        {
            var tokens = SqlTokenizer.Tokenize(sql, dialect);
            var spans = new List<StatementSpan>();
            foreach (var chunk in StatementSplitter.Split(sql, tokens, dialect))
            {
                if (chunk.IsEmpty)
                {
                    continue;
                }

                var start = chunk.TextStart;
                var end = chunk.TextEnd;
                while (start < end && char.IsWhiteSpace(sql[start]))
                {
                    start++;
                }

                while (end > start && char.IsWhiteSpace(sql[end - 1]))
                {
                    end--;
                }

                spans.Add(new StatementSpan(start, end - start));
            }

            return spans;
        }
        catch (Exception)
        {
            // Unterminated text while typing, or anything unexpected: no statements known.
            return [];
        }
    }

    /// <summary>
    /// The statement under <paramref name="offset"/>: the one that contains it (its end included); else the one just
    /// before when the cursor is on its line or the next (no blank line between); else the next one; else the last.
    /// Null when there is none.
    /// </summary>
    public static StatementSpan? At(string sql, DatabaseKind dialect, int offset)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return At(sql, Split(sql, dialect), offset);
    }

    /// <summary>
    /// What to run: the selection when it has text; otherwise the statement under the cursor
    /// (<paramref name="currentOnly"/>) or the whole text. When the text cannot be split, the whole text, so the analyzer
    /// reports the problem. Null when there is nothing but blanks.
    /// </summary>
    public static RunTarget? ForRun(
        string sql, DatabaseKind dialect, int selectionStart, int selectionEnd, int cursor, bool currentOnly)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var from = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, sql.Length);
        var to = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, sql.Length);
        if (to > from && !string.IsNullOrWhiteSpace(sql[from..to]))
        {
            return new RunTarget(sql[from..to], from);
        }

        if (string.IsNullOrWhiteSpace(sql))
        {
            return null;
        }

        if (!currentOnly)
        {
            return new RunTarget(sql, 0);
        }

        var spans = Split(sql, dialect);
        if (spans.Count == 0)
        {
            return new RunTarget(sql, 0);
        }

        var span = At(sql, spans, Math.Clamp(cursor, 0, sql.Length))!.Value;
        return new RunTarget(sql.Substring(span.Start, span.Length), span.Start);
    }

    /// <summary>1-based line and column of <paramref name="offset"/> ("\r\n", "\n" and "\r" end a line).</summary>
    public static TextPosition PositionOf(string text, int offset)
    {
        ArgumentNullException.ThrowIfNull(text);
        offset = Math.Clamp(offset, 0, text.Length);
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < offset; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 >= text.Length || text[i + 1] != '\n')))
            {
                line++;
                lineStart = i + 1;
            }
        }

        return new TextPosition(line, offset - lineStart + 1);
    }

    /// <summary>
    /// Where a database error points in the editor. <paramref name="target"/> is what ran; <paramref name="statementIndex"/>
    /// the failing statement in it; <paramref name="line"/> (1-based, within the statement) or <paramref name="position"/>
    /// (1-based character within the statement) what the database said, when it said anything. Without them, the start of
    /// the statement; without the statement, the start of what ran.
    /// </summary>
    public static TextPosition LocateError(
        string editorText, RunTarget target, DatabaseKind dialect, int? statementIndex, int? line, int? position)
    {
        ArgumentNullException.ThrowIfNull(editorText);
        ArgumentNullException.ThrowIfNull(target);

        var spans = Split(target.Text, dialect);
        var statementStart = target.Offset + (statementIndex is { } index && index >= 0 && index < spans.Count
            ? spans[index].Start
            : (spans.Count > 0 ? spans[0].Start : 0));
        var statementEnd = statementIndex is { } i && i >= 0 && i < spans.Count
            ? target.Offset + spans[i].End
            : target.Offset + target.Text.Length;

        if (position is > 0 && statementStart + position.Value - 1 <= statementEnd)
        {
            return PositionOf(editorText, statementStart + position.Value - 1);
        }

        var start = PositionOf(editorText, statementStart);
        if (line is > 1)
        {
            var last = PositionOf(editorText, statementEnd).Line;
            return new TextPosition(Math.Min(start.Line + line.Value - 1, last), 1);
        }

        return start;
    }

    private static StatementSpan? At(string sql, IReadOnlyList<StatementSpan> spans, int offset)
    {
        if (spans.Count == 0)
        {
            return null;
        }

        StatementSpan? before = null;
        foreach (var span in spans)
        {
            if (offset >= span.Start && offset <= span.End)
            {
                return span;
            }

            if (span.Start > offset)
            {
                if (before is { } previous && !HasBlankLine(sql, previous.End, offset))
                {
                    return previous;
                }

                return span;
            }

            before = span;
        }

        return before;
    }

    /// <summary>True when [from, to) holds two or more line breaks (a blank line separates the cursor from the statement).</summary>
    private static bool HasBlankLine(string sql, int from, int to)
    {
        var breaks = 0;
        for (var i = from; i < to && i < sql.Length; i++)
        {
            if (sql[i] == '\n' || (sql[i] == '\r' && (i + 1 >= sql.Length || sql[i + 1] != '\n')))
            {
                breaks++;
            }
        }

        return breaks >= 2;
    }
}

using System.Globalization;
using System.Text;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>
/// Lays out the rows of a write-preview sample as a plain-text table for a monospace block: a header, a rule and one
/// line per row, columns padded to the widest cell. Cells are cut and kept on one line.
/// </summary>
internal static class SampleTable
{
    /// <summary>Longest cell, in characters; longer values end with "…".</summary>
    private const int MaxCellLength = 40;

    private const string ColumnGap = "  ";

    /// <summary>The table text; empty when there are no rows.</summary>
    public static string Format(IReadOnlyList<ColumnInfo> columns, IReadOnlyList<object?[]> rows)
    {
        if (rows.Count == 0 || columns.Count == 0)
        {
            return "";
        }

        var header = columns.Select(column => Cell(column.Name)).ToArray();
        var cells = rows
            .Select(row => columns.Select((_, i) => Cell(i < row.Length ? Value(row[i]) : "")).ToArray())
            .ToArray();
        var widths = header.Select((name, i) => Math.Max(name.Length, cells.Max(row => row[i].Length))).ToArray();

        var text = new StringBuilder();
        AppendLine(text, header, widths);
        AppendLine(text, widths.Select(width => new string('-', width)).ToArray(), widths);
        foreach (var row in cells)
        {
            AppendLine(text, row, widths);
        }

        return text.ToString().TrimEnd('\n');
    }

    private static void AppendLine(StringBuilder text, string[] cells, int[] widths)
    {
        var line = new StringBuilder();
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0)
            {
                line.Append(ColumnGap);
            }

            line.Append(cells[i].PadRight(widths[i]));
        }

        text.Append(line.ToString().TrimEnd()).Append('\n');
    }

    /// <summary>A value as shown: NULL, dates in pt-BR, numbers with the pt-BR separators.</summary>
    private static string Value(object? value) => value switch
    {
        null => Loc.Get("Approvals", "SampleNull"),
        string text => text,
        DateTime moment => moment.ToString("dd/MM/yyyy HH:mm:ss", Formatting.Culture),
        DateTimeOffset moment => moment.ToString("dd/MM/yyyy HH:mm:ss zzz", Formatting.Culture),
        IFormattable formattable => formattable.ToString(null, Formatting.Culture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>One line, at most <see cref="MaxCellLength"/> characters.</summary>
    private static string Cell(string value)
    {
        var line = new StringBuilder(Math.Min(value.Length, MaxCellLength + 1));
        foreach (var c in value)
        {
            line.Append(char.IsControl(c) ? ' ' : c);
            if (line.Length > MaxCellLength)
            {
                break;
            }
        }

        return line.Length > MaxCellLength ? line.ToString(0, MaxCellLength - 1) + "…" : line.ToString();
    }
}

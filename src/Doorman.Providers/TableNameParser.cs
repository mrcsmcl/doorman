using System.Text;
using Doorman.Core;

namespace Doorman.Providers;

/// <summary>A table name split into an optional schema and the object name, already normalized.</summary>
internal sealed record TableName(string? Schema, string Name);

/// <summary>
/// Parses "TABLE" or "SCHEMA.TABLE" as written by the AI. Quotes ("...") and brackets ([...]) are removed;
/// unquoted Oracle names are upper-cased and unquoted PostgreSQL names lower-cased (as each server folds them),
/// quoted ones keep their case. MySQL names are quoted with backticks and never change case.
/// </summary>
internal static class TableNameParser
{
    private const string InvalidMessage = "The table must be written as TABLE or SCHEMA.TABLE.";

    public static TableName Parse(string input, DatabaseKind kind)
    {
        ArgumentNullException.ThrowIfNull(input);

        var parts = new List<NamePart>(2);
        var position = 0;
        while (true)
        {
            parts.Add(ReadPart(input, kind, ref position));
            if (position >= input.Length)
            {
                break;
            }

            // ReadPart stopped on the '.' separator; move past it.
            position++;
        }

        if (parts.Count > 2)
        {
            throw Invalid();
        }

        if (parts.Count == 1)
        {
            return new TableName(null, Normalize(parts[0], kind));
        }

        return new TableName(Normalize(parts[0], kind), Normalize(parts[1], kind));
    }

    private static string Normalize(NamePart part, DatabaseKind kind) =>
        part.Quoted || kind is DatabaseKind.SqlServer or DatabaseKind.MySql ? part.Text
        : kind == DatabaseKind.PostgreSql ? PostgreSqlNames.Fold(part.Text)
        : part.Text.ToUpperInvariant();

    private static NamePart ReadPart(string input, DatabaseKind kind, ref int position)
    {
        var index = position;
        while (index < input.Length && char.IsWhiteSpace(input[index]))
        {
            index++;
        }

        NamePart part;
        var mySql = kind == DatabaseKind.MySql;
        if (index < input.Length && (mySql ? input[index] == '`' : input[index] is '"' or '['))
        {
            var close = input[index] == '[' ? ']' : input[index];
            index++;
            var text = new StringBuilder();
            while (true)
            {
                if (index >= input.Length)
                {
                    throw Invalid();
                }

                if (input[index] == close)
                {
                    if (index + 1 < input.Length && input[index + 1] == close)
                    {
                        // Doubled closing character is an escaped character ("" or ]]).
                        text.Append(close);
                        index += 2;
                        continue;
                    }

                    index++;
                    break;
                }

                text.Append(input[index]);
                index++;
            }

            while (index < input.Length && char.IsWhiteSpace(input[index]))
            {
                index++;
            }

            if (index < input.Length && input[index] != '.')
            {
                throw Invalid();
            }

            if (text.Length == 0)
            {
                throw Invalid();
            }

            part = new NamePart(text.ToString(), true);
        }
        else
        {
            var start = index;
            while (index < input.Length && input[index] != '.')
            {
                if (mySql ? input[index] == '`' : input[index] is '"' or '[' or ']')
                {
                    throw Invalid();
                }

                index++;
            }

            var text = input[start..index].Trim();
            if (text.Length == 0)
            {
                throw Invalid();
            }

            part = new NamePart(text, false);
        }

        position = index;
        return part;
    }

    private static ArgumentException Invalid() => new(InvalidMessage, "table");

    private readonly record struct NamePart(string Text, bool Quoted);
}

namespace Doorman.Providers;

/// <summary>PostgreSQL identifier rules shared by the provider and the name parser.</summary>
internal static class PostgreSqlNames
{
    /// <summary>Folds an unquoted identifier the way the server does: ASCII letters to lower case, nothing else.</summary>
    public static string Fold(string name) =>
        string.Create(name.Length, name, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = char.IsAsciiLetterUpper(source[i]) ? (char)(source[i] + 32) : source[i];
            }
        });

    /// <summary>Always-quoted identifier ("name", inner quotes doubled), for to_regclass and similar parsers.</summary>
    public static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>"schema"."name", or "name" alone (resolved through the search path) when there is no schema.</summary>
    public static string QuoteQualified(string? schema, string name) =>
        schema is null ? Quote(name) : Quote(schema) + "." + Quote(name);
}

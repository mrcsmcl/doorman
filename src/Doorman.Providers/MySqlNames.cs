namespace Doorman.Providers;

/// <summary>MySQL identifier quoting.</summary>
internal static class MySqlNames
{
    /// <summary>`name`, inner backticks doubled.</summary>
    public static string Quote(string name) => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`";

    public static string QuoteQualified(string schema, string name) => Quote(schema) + "." + Quote(name);
}

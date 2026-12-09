namespace Doorman.App.Services;

/// <summary>
/// Where doorman.db and the logs live: next to the executable by default, overridable with
/// "--data-dir &lt;folder&gt;" or the DOORMAN_DATA_DIR environment variable (for development).
/// </summary>
internal static class DataDirectory
{
    public const string DatabaseFileName = "doorman.db";

    public static string Resolve(IReadOnlyList<string> commandLine)
    {
        for (var i = 0; i < commandLine.Count - 1; i++)
        {
            if (string.Equals(commandLine[i], "--data-dir", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(commandLine[i + 1]);
            }
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("DOORMAN_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        return AppContext.BaseDirectory;
    }

    public static bool IsWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool HasArgument(IReadOnlyList<string> commandLine, string argument) =>
        commandLine.Any(a => string.Equals(a, argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>"--port &lt;n&gt;": MCP port for this run only (never saved). Null when absent or invalid.</summary>
    public static int? GetPort(IReadOnlyList<string> commandLine) =>
        int.TryParse(GetValue(commandLine, "--port"), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535
            ? port
            : null;

    /// <summary>Value following <paramref name="argument"/>, or null.</summary>
    public static string? GetValue(IReadOnlyList<string> commandLine, string argument)
    {
        for (var i = 0; i < commandLine.Count - 1; i++)
        {
            if (string.Equals(commandLine[i], argument, StringComparison.OrdinalIgnoreCase))
            {
                return commandLine[i + 1];
            }
        }

        return null;
    }
}

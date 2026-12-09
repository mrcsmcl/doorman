using System.Text.RegularExpressions;

namespace Doorman.Bridge;

/// <summary>Settings of one bridge run, taken from the command line.</summary>
/// <param name="Url">Doorman MCP endpoint, for example http://127.0.0.1:7410/mcp.</param>
/// <param name="TokenEnvironmentVariable">Name of the environment variable that holds the client token.</param>
/// <param name="Verbose">True to log debug messages to stderr.</param>
public sealed record BridgeOptions(Uri Url, string TokenEnvironmentVariable, bool Verbose);

/// <summary>Outcome of parsing the command line: exactly one of the three fields is meaningful.</summary>
/// <param name="Options">The settings to run with, when the arguments are valid.</param>
/// <param name="ShowHelp">True when --help was requested.</param>
/// <param name="Error">A message describing the first invalid argument.</param>
public sealed record BridgeArgumentsResult(BridgeOptions? Options, bool ShowHelp, string? Error);

/// <summary>Parses <c>Doorman.Bridge.exe [--url &lt;url&gt;] [--token-env &lt;VARIABLE&gt;] [--verbose]</c>.</summary>
public static partial class BridgeArguments
{
    /// <summary>Default Doorman endpoint (docs/PLAN.md section 5).</summary>
    public const string DefaultUrl = "http://127.0.0.1:7410/mcp";

    /// <summary>Default environment variable that holds the client token.</summary>
    public const string DefaultTokenEnvironmentVariable = "DOORMAN_TOKEN";

    /// <summary>Text printed by --help and after an invalid argument.</summary>
    public const string Usage =
        "Usage: Doorman.Bridge.exe [--url <http://127.0.0.1:7410/mcp>] [--token-env <VARIABLE_NAME>] [--verbose]\n" +
        "  --url <url>            Doorman MCP endpoint. Default: " + DefaultUrl + "\n" +
        "  --token-env <name>     Environment variable that holds the client token. Default: " +
        DefaultTokenEnvironmentVariable + "\n" +
        "  --verbose              Log debug messages to stderr.\n" +
        "  --help                 Show this help and exit.\n" +
        "The protocol uses stdin and stdout; all logs go to stderr.";

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvironmentVariableName();

    /// <summary>Parses the arguments. Stops at the first invalid argument.</summary>
    public static BridgeArgumentsResult Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var url = DefaultUrl;
        var tokenVariable = DefaultTokenEnvironmentVariable;
        var verbose = false;
        var showHelp = false;

        for (var i = 0; i < args.Count; i++)
        {
            var argument = args[i];
            string? inlineValue = null;
            var equals = argument.IndexOf('=');
            var name = argument;
            if (argument.StartsWith("--", StringComparison.Ordinal) && equals > 0)
            {
                name = argument[..equals];
                inlineValue = argument[(equals + 1)..];
            }

            switch (name)
            {
                case "--url":
                case "--token-env":
                {
                    var value = inlineValue;
                    if (value is null)
                    {
                        if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        {
                            return Invalid($"{name} needs a value.");
                        }

                        value = args[++i];
                    }

                    if (name == "--url")
                    {
                        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                        {
                            return Invalid("--url must be an absolute http:// or https:// address.");
                        }

                        url = value;
                    }
                    else
                    {
                        if (!EnvironmentVariableName().IsMatch(value))
                        {
                            return Invalid("--token-env must be an environment variable name (letters, digits and underscores).");
                        }

                        tokenVariable = value;
                    }

                    break;
                }

                case "--verbose" when inlineValue is null:
                    verbose = true;
                    break;

                case "--help" when inlineValue is null:
                    showHelp = true;
                    break;

                default:
                    return Invalid($"Unknown or invalid argument '{argument}'.");
            }
        }

        if (showHelp)
        {
            return new BridgeArgumentsResult(null, ShowHelp: true, Error: null);
        }

        return new BridgeArgumentsResult(
            new BridgeOptions(new Uri(url, UriKind.Absolute), tokenVariable, verbose),
            ShowHelp: false,
            Error: null);
    }

    private static BridgeArgumentsResult Invalid(string message) => new(null, ShowHelp: false, Error: message);
}

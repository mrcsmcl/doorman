using System.Diagnostics;

namespace Doorman.ClientConfig;

/// <summary>Finds "claude" on PATH and runs "claude mcp remove/add". Output is never logged: it may echo the token.</summary>
public sealed class ProcessClaudeCli : IClaudeCli
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly Lazy<string?> _executable;

    public ProcessClaudeCli()
        : this(Environment.GetEnvironmentVariable("PATH"))
    {
    }

    public ProcessClaudeCli(string? pathVariable)
    {
        _executable = new Lazy<string?>(() => FindOnPath(pathVariable));
    }

    public bool IsAvailable => _executable.Value is not null;

    public bool ReplaceUserServer(string url, string token)
    {
        if (_executable.Value is not { } executable)
        {
            return false;
        }

        // A missing server makes "remove" fail; that is fine.
        Run(executable, "mcp", "remove", "doorman", "--scope", "user");
        return Run(
            executable,
            "mcp", "add", "--scope", "user", "--transport", "http", "doorman", url,
            "--header", "Authorization: Bearer " + token);
    }

    /// <summary>First "claude.exe" or "claude.cmd" in the PATH folders, or null.</summary>
    internal static string? FindOnPath(string? pathVariable)
    {
        if (string.IsNullOrWhiteSpace(pathVariable))
        {
            return null;
        }

        foreach (var folder in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in new[] { "claude.exe", "claude.cmd" })
            {
                try
                {
                    var candidate = Path.Combine(folder.Trim('"'), name);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // A malformed PATH entry.
                }
            }
        }

        return null;
    }

    private static bool Run(string executable, params string[] arguments)
    {
        var isScript = executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        var info = new ProcessStartInfo(isScript ? "cmd.exe" : executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (isScript)
        {
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(executable);
        }

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return false;
            }

            // Drain the pipes so the child cannot block on a full buffer.
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (!process.WaitForExit(Timeout))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}

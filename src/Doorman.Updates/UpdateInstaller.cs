using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Doorman.Updates;

/// <summary>
/// Hands the install over to a hidden PowerShell that waits for Doorman to exit, runs msiexec on the verified MSI and
/// starts Doorman again. The caller exits the app right after <see cref="Start"/>.
/// The script is a constant: paths and the process id travel in environment variables of the child process, so no path
/// is ever pasted into a command line or a script (spaces and quotes in a path cannot change what runs).
/// </summary>
public sealed class UpdateInstaller
{
    internal const string PidVariable = "DOORMAN_UPDATE_PID";
    internal const string MsiVariable = "DOORMAN_UPDATE_MSI";
    internal const string ExeVariable = "DOORMAN_UPDATE_EXE";
    internal const string InstallerVariable = "DOORMAN_UPDATE_INSTALLER";
    internal const string WaitVariable = "DOORMAN_UPDATE_WAIT_SECONDS";

    /// <summary>How long the script waits for Doorman to exit before giving up (nothing is installed then).</summary>
    public const int DefaultWaitSeconds = 60;

    /// <summary>
    /// 1. wait for the PID to exit (timeout: leave without installing); 2. msiexec /i msi /passive /norestart, wait;
    /// 3. start Doorman.exe again whatever the install result was (an old version is better than none).
    /// </summary>
    internal const string Script = """
        $ErrorActionPreference = 'Stop'
        $installer = $env:DOORMAN_UPDATE_INSTALLER
        $msi = $env:DOORMAN_UPDATE_MSI
        $exe = $env:DOORMAN_UPDATE_EXE
        $wait = [int]$env:DOORMAN_UPDATE_WAIT_SECONDS
        $processId = [int]$env:DOORMAN_UPDATE_PID
        'DOORMAN_UPDATE_PID','DOORMAN_UPDATE_MSI','DOORMAN_UPDATE_EXE','DOORMAN_UPDATE_INSTALLER','DOORMAN_UPDATE_WAIT_SECONDS' | ForEach-Object { Remove-Item "Env:$_" -ErrorAction SilentlyContinue }
        $app = Get-Process -Id $processId -ErrorAction SilentlyContinue
        if ($app -and -not $app.WaitForExit($wait * 1000)) { exit 2 }
        try { Start-Process -FilePath $installer -ArgumentList ('/i "{0}" /passive /norestart' -f $msi) -Wait } catch { }
        if (Test-Path -LiteralPath $exe) { Start-Process -FilePath $exe }
        """;

    private readonly ILogger _logger;

    public UpdateInstaller(ILogger logger) => _logger = logger;

    /// <summary>
    /// Windows PowerShell by full path: a bare "powershell.exe" is searched in the app folder first, which is
    /// writable by the user.
    /// </summary>
    public static string PowerShellPath =>
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>The msiexec that ships with Windows.</summary>
    public static string DefaultInstallerPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");

    /// <summary>Builds the process to start. Nothing is started here.</summary>
    /// <param name="msiPath">A verified MSI.</param>
    /// <param name="relaunchExePath">The Doorman.exe to start after the install.</param>
    /// <param name="processId">Process to wait for (the running Doorman).</param>
    /// <param name="installerPath">msiexec; only tests use something else.</param>
    public static ProcessStartInfo BuildStartInfo(
        string msiPath,
        string relaunchExePath,
        int processId,
        string? installerPath = null,
        int waitSeconds = DefaultWaitSeconds)
    {
        var info = new ProcessStartInfo(PowerShellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-Command", Script })
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment[PidVariable] = processId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        info.Environment[MsiVariable] = msiPath;
        info.Environment[ExeVariable] = relaunchExePath;
        info.Environment[InstallerVariable] = installerPath ?? DefaultInstallerPath;
        info.Environment[WaitVariable] = waitSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return info;
    }

    /// <summary>Starts the hand-over for the current process. The caller must exit the app afterwards.</summary>
    public void Start(VerifiedUpdate update, string relaunchExePath)
    {
        if (!File.Exists(update.MsiPath))
        {
            throw new FileNotFoundException("The verified MSI is gone.", update.MsiPath);
        }

        var info = BuildStartInfo(update.MsiPath, relaunchExePath, Environment.ProcessId);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the installer script.");
        _logger.LogInformation("Install of {Version} handed over (script pid {Pid}); Doorman will exit", UpdateAssets.Format(update.Version), process.Id);
    }
}

using System.Diagnostics;

namespace Doorman.Updates.Tests;

public sealed class UpdateInstallerTests : IDisposable
{
    private readonly string _root = Samples.TempFolder();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Script_is_constant_and_carries_no_path()
    {
        const string msi = @"C:\Temp\O'Brien's update\Doorman-0.2.0.msi";
        var info = UpdateInstaller.BuildStartInfo(msi, @"C:\Users\a b\Doorman.exe", 1234);

        Assert.Equal(UpdateInstaller.PowerShellPath, info.FileName);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.Equal(UpdateInstaller.Script, info.ArgumentList[^1]);
        Assert.Equal("-Command", info.ArgumentList[^2]);
        Assert.Contains("-NoProfile", info.ArgumentList);
        Assert.Contains("-ExecutionPolicy", info.ArgumentList);
        Assert.All(info.ArgumentList, a => Assert.DoesNotContain("O'Brien", a));
        Assert.Contains("/passive /norestart", UpdateInstaller.Script);
    }

    [Fact]
    public void Paths_and_pid_travel_untouched_in_the_environment()
    {
        const string msi = @"C:\Temp\O'Brien's update\Doorman-0.2.0.msi";
        const string exe = @"C:\Users\a b\Programs\Doorman\Doorman.exe";

        var info = UpdateInstaller.BuildStartInfo(msi, exe, 4321, waitSeconds: 7);

        Assert.Equal(msi, info.Environment[UpdateInstaller.MsiVariable]);
        Assert.Equal(exe, info.Environment[UpdateInstaller.ExeVariable]);
        Assert.Equal("4321", info.Environment[UpdateInstaller.PidVariable]);
        Assert.Equal("7", info.Environment[UpdateInstaller.WaitVariable]);
        Assert.EndsWith("msiexec.exe", info.Environment[UpdateInstaller.InstallerVariable], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runs the real script with stub "msiexec" and "Doorman.exe" in a folder with spaces and a single quote.</summary>
    [Fact]
    public async Task Script_installs_then_relaunches_with_awkward_paths()
    {
        var folder = Path.Combine(_root, "O'Brien's folder");
        Directory.CreateDirectory(folder);
        var msi = Path.Combine(folder, "Doorman-0.2.0.msi");
        var log = Path.Combine(folder, "log.txt");
        var installer = Path.Combine(folder, "fake msiexec.cmd");
        var exe = Path.Combine(folder, "fake Doorman.cmd");
        await File.WriteAllTextAsync(msi, "x");
        await File.WriteAllTextAsync(installer, $"@echo off\r\necho INSTALL %* >> \"{log}\"\r\n");
        await File.WriteAllTextAsync(exe, $"@echo off\r\necho RELAUNCH >> \"{log}\"\r\n");

        // A short-lived process stands in for Doorman: the script must wait for it.
        using var app = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false })!;
        var info = UpdateInstaller.BuildStartInfo(msi, exe, app.Id, installer, waitSeconds: 30);
        info.RedirectStandardError = true;

        using var script = Process.Start(info)!;
        Assert.True(script.WaitForExit(60_000), "script did not finish");
        Assert.Equal(0, script.ExitCode);

        // Start-Process of the stub .cmd is asynchronous for the relaunch: give it a moment.
        for (var i = 0; i < 50 && (!File.Exists(log) || !File.ReadAllText(log).Contains("RELAUNCH")); i++)
        {
            await Task.Delay(100);
        }

        var lines = File.ReadAllLines(log).Select(l => l.TrimEnd()).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Equal($"INSTALL /i \"{msi}\" /passive /norestart", lines[0]);
        Assert.Equal("RELAUNCH", lines[1]);
        Assert.True(app.HasExited);
    }

    [Fact]
    public async Task Script_gives_up_without_installing_when_the_app_does_not_exit()
    {
        var log = Path.Combine(_root, "log.txt");
        Directory.CreateDirectory(_root);
        var installer = Path.Combine(_root, "msiexec.cmd");
        await File.WriteAllTextAsync(installer, $"@echo off\r\necho INSTALL >> \"{log}\"\r\n");
        var msi = Path.Combine(_root, "a.msi");
        await File.WriteAllTextAsync(msi, "x");

        using var app = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            var info = UpdateInstaller.BuildStartInfo(msi, Path.Combine(_root, "none.exe"), app.Id, installer, waitSeconds: 2);
            using var script = Process.Start(info)!;
            Assert.True(script.WaitForExit(60_000));
            Assert.Equal(2, script.ExitCode);
            Assert.False(File.Exists(log));
        }
        finally
        {
            app.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void Start_refuses_when_the_msi_is_missing()
    {
        var installer = new UpdateInstaller(Samples.Quiet);

        Assert.Throws<FileNotFoundException>(() =>
            installer.Start(new VerifiedUpdate(Path.Combine(_root, "missing.msi"), new Version(0, 2, 0)), @"C:\x\Doorman.exe"));
    }
}

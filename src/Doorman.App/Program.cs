using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Doorman.App;

/// <summary>
/// Custom entry point: only one Doorman may run per data folder. A second launch on the same folder hands
/// its activation to the running instance (which brings its window to the front) and exits. A different
/// folder ("--data-dir") is a separate instance, so development copies never take over the real one.
/// </summary>
public static class Program
{
    private const string InstanceKeyPrefix = "Doorman.Main.";

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        if (RedirectedToRunningInstance())
        {
            return 0;
        }

        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });

        return 0;
    }

    private static bool RedirectedToRunningInstance()
    {
        var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey());
        if (mainInstance.IsCurrent)
        {
            return false;
        }

        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        // Run on a worker thread: blocking the STA thread on this async call can deadlock.
        Task.Run(() => mainInstance.RedirectActivationToAsync(activation).AsTask().Wait()).Wait();
        return true;
    }

    private static string InstanceKey()
    {
        var folder = Services.DataDirectory.Resolve(Environment.GetCommandLineArgs())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder));
        return InstanceKeyPrefix + Convert.ToHexString(hash, 0, 8);
    }
}

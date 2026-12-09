using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Doorman.App;

/// <summary>
/// Custom entry point: only one Doorman may run per Windows user. A second launch hands its
/// activation to the running instance (which brings its window to the front) and exits.
/// </summary>
public static class Program
{
    private const string InstanceKey = "Doorman.Main";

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
        var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (mainInstance.IsCurrent)
        {
            return false;
        }

        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        // Run on a worker thread: blocking the STA thread on this async call can deadlock.
        Task.Run(() => mainInstance.RedirectActivationToAsync(activation).AsTask().Wait()).Wait();
        return true;
    }
}

using System.Runtime.InteropServices;
using Doorman.Security;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;

namespace Doorman.App.Services;

/// <summary>
/// The Windows clipboard for "Copiar senha". Text goes in with <c>IsAllowedInHistory = false</c> (not in Win+V) and
/// <c>IsRoamable = false</c> (not synced to other devices), and is never flushed, so it does not outlive the app.
/// Every call runs on the UI thread, which the clipboard requires; a clipboard held by another program reads as a
/// failure instead of an exception.
/// </summary>
internal sealed class WindowsSecretClipboard : ISecretClipboard
{
    private readonly DispatcherQueue _dispatcher;

    /// <param name="dispatcher">The UI thread's queue.</param>
    public WindowsSecretClipboard(DispatcherQueue dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
    }

    public Task<bool> SetSecretTextAsync(string text) => OnUiThread(() =>
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            return Task.FromResult(Clipboard.SetContentWithOptions(
                package,
                new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }));
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            return Task.FromResult(false);
        }
    }, fallback: false);

    public Task<string?> GetTextAsync() => OnUiThread(async () =>
    {
        try
        {
            var content = Clipboard.GetContent();
            return content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : null;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            return (string?)null;
        }
    }, fallback: null);

    public Task ClearAsync() => OnUiThread(() =>
    {
        try
        {
            Clipboard.Clear();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            // Another program holds the clipboard: nothing more can be done.
        }

        return Task.FromResult(true);
    }, fallback: false);

    /// <summary>Runs <paramref name="action"/> on the UI thread; <paramref name="fallback"/> when that thread is gone (app closing).</summary>
    private Task<T> OnUiThread<T>(Func<Task<T>> action, T fallback)
    {
        if (_dispatcher.HasThreadAccess)
        {
            return action();
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                completion.SetResult(await action());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        if (!queued)
        {
            completion.SetResult(fallback);
        }

        return completion.Task;
    }
}

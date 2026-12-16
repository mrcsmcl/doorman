using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Doorman.App.Services;

/// <summary>
/// Locks down the WebView2 that hosts the Console page. The app is unpackaged, so it creates the environment itself, once
/// per process, with the browser data in Doorman's data folder ("WebView2"). The page is a local folder of the install
/// (Web\Console) mapped to https://console.doorman/; navigation anywhere else, new windows, downloads and permission
/// requests are refused; the page's CSP allows no network. Host objects are off, so the page reaches the app only through
/// web messages (see <see cref="Doorman.Gateway.ConsoleBridge"/>), and only from that origin. Dev tools exist in Debug
/// builds only; the context menu keeps cut, copy, paste and select all; browser shortcuts (F5, Ctrl+P...) are off so the
/// page can use them.
/// </summary>
internal static class ConsoleWebView
{
    /// <summary>Host name the page folder is served under.</summary>
    public const string HostName = "console.doorman";

    /// <summary>Origin every navigation and web message must come from.</summary>
    public const string Origin = "https://" + HostName + "/";

    private const string StartPage = Origin + "index.html";

    private static readonly string[] AllowedMenuItems = ["cut", "copy", "paste", "selectAll"];

    private static Task<CoreWebView2Environment>? _environment;

    /// <summary>Folder of the page files, copied next to the executable (and into the MSI) by the build.</summary>
    public static string ContentFolder => Path.Combine(AppContext.BaseDirectory, "Web", "Console");

    /// <summary>False when the WebView2 runtime is not installed (or cannot be found).</summary>
    public static bool IsRuntimeAvailable()
    {
        try
        {
            return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch (Exception)
        {
            // Missing or broken runtime (COMException, FileNotFoundException...): the page shows a message instead.
            return false;
        }
    }

    /// <summary>
    /// Prepares <paramref name="view"/> and opens the page. <paramref name="onMessage"/> receives the text of each web
    /// message sent by the page from <see cref="Origin"/>; anything else is dropped before it.
    /// </summary>
    public static async Task InitializeAsync(WebView2 view, Action<string> onMessage)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(onMessage);

        var environment = await GetEnvironmentAsync();
        await view.EnsureCoreWebView2Async(environment);
        var core = view.CoreWebView2;

        var settings = core.Settings;
#if DEBUG
        settings.AreDevToolsEnabled = true;
#else
        settings.AreDevToolsEnabled = false;
#endif
        settings.AreHostObjectsAllowed = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsWebMessageEnabled = true;

        core.SetVirtualHostNameToFolderMapping(HostName, ContentFolder, CoreWebView2HostResourceAccessKind.Deny);

        core.NavigationStarting += (_, args) => args.Cancel = !IsOwnPage(args.Uri);
        core.FrameNavigationStarting += (_, args) => args.Cancel = !IsOwnPage(args.Uri);
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.DownloadStarting += (_, args) =>
        {
            args.Cancel = true;
            args.Handled = true;
        };
        core.PermissionRequested += (_, args) =>
        {
            args.State = CoreWebView2PermissionState.Deny;
            args.Handled = true;
        };
        core.ContextMenuRequested += (_, args) => LimitMenu(args.MenuItems);
        core.WebMessageReceived += (_, args) =>
        {
            if (!IsOwnPage(args.Source))
            {
                return;
            }

            string text;
            try
            {
                text = args.TryGetWebMessageAsString();
            }
            catch (ArgumentException)
            {
                // Not a string (postMessage of an object): outside the protocol.
                return;
            }

            onMessage(text);
        };

        core.Navigate(StartPage);
    }

    /// <summary>Sends one message (already serialized by the bridge) to the page.</summary>
    public static void Post(WebView2 view, string json)
    {
        if (view.CoreWebView2 is { } core && IsOwnPage(core.Source))
        {
            core.PostWebMessageAsString(json);
        }
    }

    /// <summary>After a failure, lets a later visit try again (e.g. after the runtime is installed).</summary>
    public static void ForgetFailedEnvironment()
    {
        if (_environment is { IsCompleted: true, IsCompletedSuccessfully: false })
        {
            _environment = null;
        }
    }

    private static Task<CoreWebView2Environment> GetEnvironmentAsync() =>
        _environment ??= CreateEnvironmentAsync();

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var userData = Path.Combine(AppServices.Current.DataDirectory, "WebView2");
        Directory.CreateDirectory(userData);
        var options = new CoreWebView2EnvironmentOptions { Language = "pt-BR" };
        return await CoreWebView2Environment.CreateWithOptionsAsync(null, userData, options);
    }

    private static bool IsOwnPage(string? uri) =>
        uri is not null && uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase);

    private static void LimitMenu(IList<CoreWebView2ContextMenuItem> items)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!AllowedMenuItems.Contains(items[i].Name, StringComparer.Ordinal))
            {
                items.RemoveAt(i);
            }
        }
    }
}

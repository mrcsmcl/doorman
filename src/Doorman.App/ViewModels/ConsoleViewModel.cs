using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Doorman.Gateway;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>One connection in the Console's picker: name, engine and the environment badge.</summary>
public sealed class ConsoleConnectionItem
{
    internal ConsoleConnectionItem(ConnectionProfile profile)
    {
        Id = profile.Id;
        Name = profile.Name;
        Kind = profile.Kind;
        Environment = profile.Environment;
        KindText = Loc.Enum(profile.Kind);
        EnvironmentText = Loc.Enum(profile.Environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(profile.Environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(profile.Environment);
    }

    public Guid Id { get; }

    public string Name { get; }

    public DatabaseKind Kind { get; }

    public EnvironmentKind Environment { get; }

    public string KindText { get; }

    public string EnvironmentText { get; }

    public Brush EnvironmentBackground { get; }

    public Brush EnvironmentForeground { get; }

    public bool IsProduction => Environment == EnvironmentKind.Production;

    /// <summary>What the page may know about it (no address, user or password).</summary>
    internal ConsoleConnectionView ToView() => new(Name, Kind, Environment);
}

/// <summary>
/// State of the Console page (phase 4.0): the connection picker with its environment, the production banner and the bridge
/// to the web page. The page owns the WebView2; it hands every web message to <see cref="HandlePageMessage"/> and posts
/// what <see cref="MessageForPage"/> raises. Every message is validated by <see cref="ConsoleBridge"/>.
/// </summary>
public sealed partial class ConsoleViewModel : ObservableObject, IDisposable
{
    private readonly IConnectionRepository _connections;
    private readonly DispatcherQueue _dispatcher;
    private bool _pageReady;
    private bool _dark;

    public ConsoleViewModel(IConnectionRepository connections)
    {
        _connections = connections;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _connections.Changed += OnConnectionsChanged;
        IsRuntimeMissing = !ConsoleWebView.IsRuntimeAvailable();
        Reload();
    }

    /// <summary>Raised with a serialized message the page must receive.</summary>
    public event EventHandler<string>? MessageForPage;

    public ObservableCollection<ConsoleConnectionItem> Connections { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProduction))]
    public partial ConsoleConnectionItem? SelectedConnection { get; set; }

    /// <summary>The red banner: the selected connection is production (writes ask first).</summary>
    public bool IsProduction => SelectedConnection?.IsProduction == true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoConnections))]
    public partial bool HasConnections { get; set; }

    public bool NoConnections => !HasConnections;

    /// <summary>The WebView2 runtime is not installed: the page shows a message instead of the browser.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBrowser))]
    public partial bool IsRuntimeMissing { get; set; }

    /// <summary>The browser could not start (runtime present but failing).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBrowser))]
    public partial bool HasBrowserError { get; set; }

    public bool ShowsBrowser => !IsRuntimeMissing && !HasBrowserError;

    /// <summary>Called by the page with the text of a web message from the Console origin.</summary>
    public void HandlePageMessage(string? json)
    {
        if (!ConsoleBridge.TryParse(json, out var message, out var error, out var id))
        {
            Send(new ConsoleHostError(id, error ?? ConsoleBridge.InvalidMessage));
            return;
        }

        switch (message)
        {
            case ConsolePageReady:
                _pageReady = true;
                Send(new ConsoleHostTheme(null, _dark));
                SendConnection();
                break;

            case ConsolePageEcho echo:
                Send(new ConsoleHostEcho(echo.Id, echo.Text));
                break;
        }
    }

    /// <summary>Called by the page with the theme it shows (and whenever it changes).</summary>
    public void SetTheme(bool dark)
    {
        _dark = dark;
        if (_pageReady)
        {
            Send(new ConsoleHostTheme(null, dark));
        }
    }

    /// <summary>The page could not start the browser.</summary>
    public void ReportBrowserFailure() => HasBrowserError = true;

    public void Dispose() => _connections.Changed -= OnConnectionsChanged;

    partial void OnSelectedConnectionChanged(ConsoleConnectionItem? value) => SendConnection();

    private void SendConnection()
    {
        if (_pageReady)
        {
            Send(new ConsoleHostConnection(null, SelectedConnection?.ToView()));
        }
    }

    private void Send(ConsoleHostMessage message) => MessageForPage?.Invoke(this, ConsoleBridge.Serialize(message));

    private void OnConnectionsChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(Reload);

    /// <summary>Every saved connection, enabled or not: the Console is the owner's, not bound by the AI switches.</summary>
    private void Reload()
    {
        var selectedId = SelectedConnection?.Id;
        var items = _connections.GetAll().Select(profile => new ConsoleConnectionItem(profile)).ToArray();
        Connections.Clear();
        foreach (var item in items)
        {
            Connections.Add(item);
        }

        HasConnections = items.Length > 0;
        SelectedConnection = items.FirstOrDefault(item => item.Id == selectedId) ?? items.FirstOrDefault();
    }
}

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.ClientConfig;
using Doorman.Core;
using Microsoft.UI.Dispatching;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the Clientes de IA screen: the client cards, the "exigir token" warning and the create, edit,
/// token, enable and delete actions. Dialogs belong to the page; it reacts to the events below.
/// </summary>
public sealed partial class ClientsViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private readonly IClientRepository _clients;
    private readonly IConnectionRepository _connections;
    private readonly IClientTokenService _tokens;
    private readonly ISettingsStore _settings;
    private readonly IEventLog _events;
    private readonly ClientConfigService _configFiles;
    private readonly TimeProvider _time;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _refreshTimer;

    public ClientsViewModel(
        IClientRepository clients,
        IConnectionRepository connections,
        IClientTokenService tokens,
        ISettingsStore settings,
        IEventLog events,
        ClientConfigService configFiles,
        TimeProvider time)
    {
        _clients = clients;
        _connections = connections;
        _tokens = tokens;
        _settings = settings;
        _events = events;
        _configFiles = configFiles;
        _time = time;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _clients.Changed += OnChanged;
        _connections.Changed += OnChanged;
        _settings.Changed += OnChanged;

        _refreshTimer = _dispatcher.CreateTimer();
        _refreshTimer.Interval = RefreshInterval;
        _refreshTimer.Tick += (_, _) => Reload();
        _refreshTimer.Start();

        Reload();
    }

    public ObservableCollection<ClientItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <summary>True when "Exigir token dos clientes" is off, so any local program can use Doorman.</summary>
    [ObservableProperty]
    public partial bool ShowTokenWarning { get; set; }

    public event EventHandler<ClientItemViewModel>? EditRequested;

    public event EventHandler<ClientItemViewModel>? ShowConfigRequested;

    public event EventHandler<ClientItemViewModel>? RegenerateRequested;

    public event EventHandler<ClientItemViewModel>? ConfigureRequested;

    public event EventHandler<ClientItemViewModel>? DeleteRequested;

    /// <summary>Port of the MCP server, used in the configuration snippets.</summary>
    public int Port => _settings.Load().Port;

    /// <summary>Connections offered by the "Conexões" checklist of the client dialog.</summary>
    public IReadOnlyList<ConnectionOption> ConnectionOptions() =>
        _connections.GetAll().Select(profile => new ConnectionOption(profile)).ToArray();

    /// <summary>Connections the client may use now; empty means all.</summary>
    public IReadOnlyList<Guid> SelectedConnectionIds(Guid clientId) =>
        _clients.GetById(clientId)?.AllowedConnectionIds ?? Array.Empty<Guid>();

    public void Reload()
    {
        var now = _time.GetUtcNow();
        var names = _connections.GetAll().ToDictionary(profile => profile.Id, profile => profile.Name);
        var existing = Items.ToDictionary(item => item.Id);
        var next = new List<ClientItemViewModel>();
        foreach (var client in _clients.GetAll())
        {
            if (existing.TryGetValue(client.Id, out var item))
            {
                item.Update(client, names, now);
                next.Add(item);
            }
            else
            {
                next.Add(new ClientItemViewModel(this, client, names, now));
            }
        }

        if (!next.SequenceEqual(Items))
        {
            Items.Clear();
            foreach (var item in next)
            {
                Items.Add(item);
            }
        }

        IsEmpty = Items.Count == 0;
        ShowTokenWarning = !_settings.Load().RequireClientToken;
    }

    /// <summary>Creates a client and returns it with its token (shown once).</summary>
    public (AiClient Client, GeneratedToken Token) Create(string name, AiClientKind kind, IReadOnlyList<Guid> connectionIds, bool readOnly = false)
    {
        var token = _tokens.Generate();
        var client = new AiClient
        {
            Name = name,
            Kind = kind,
            TokenHash = token.Hash,
            TokenPrefix = token.Prefix,
            AllowedConnectionIds = connectionIds,
            ReadOnly = readOnly,
            CreatedAt = _time.GetUtcNow(),
        };
        _clients.Save(client);
        _events.Add(AppEventType.ClientCreated, name);
        Reload();
        return (client, token);
    }

    public void Update(Guid id, string name, AiClientKind kind, IReadOnlyList<Guid> connectionIds, bool readOnly = false)
    {
        var client = _clients.GetById(id);
        if (client is null)
        {
            return;
        }

        _clients.Save(client with { Name = name, Kind = kind, AllowedConnectionIds = connectionIds, ReadOnly = readOnly });
        _events.Add(AppEventType.ClientUpdated, name);
        Reload();
    }

    /// <summary>Replaces the token: the old one stops working at once.</summary>
    public GeneratedToken Regenerate(ClientItemViewModel item)
    {
        var client = _clients.GetById(item.Id) ?? throw new InvalidOperationException("Client not found.");
        var token = _tokens.Generate();
        _clients.Save(client with { TokenHash = token.Hash, TokenPrefix = token.Prefix });
        _events.Add(AppEventType.ClientTokenRegenerated, client.Name);
        Reload();
        return token;
    }

    public void SetEnabled(ClientItemViewModel item, bool enabled)
    {
        if (item.IsEnabled == enabled)
        {
            return;
        }

        var client = _clients.GetById(item.Id);
        if (client is null)
        {
            return;
        }

        _clients.Save(client with { IsEnabled = enabled });
        _events.Add(AppEventType.ClientUpdated, client.Name);
        Reload();
    }

    public void Delete(ClientItemViewModel item)
    {
        _clients.Delete(item.Id);
        _events.Add(AppEventType.ClientDeleted, item.Name);
        Reload();
    }

    /// <summary>The automatic-configuration part of the token dialog, for a client whose token is known now.</summary>
    public ClientConfigureViewModel BeginConfigure(Guid clientId, AiClientKind kind, string token) =>
        new(this, clientId, kind, token);

    /// <summary>Files Doorman wrote for the client earlier.</summary>
    internal IReadOnlyList<ClientConfigTarget> StoredTargets(Guid clientId) =>
        _clients.GetById(clientId)?.ConfigTargets ?? [];

    /// <summary>Every detected tool file with what writing would change in it.</summary>
    internal IReadOnlyList<(ConfigFileTarget Target, ConfigPreview Preview)> PreviewConfig(string token)
    {
        var port = Port;
        return _configFiles.Detect()
            .Select(target => (target, _configFiles.Preview(target, port, token)))
            .ToArray();
    }

    /// <summary>Writes the chosen files and remembers them on the client (a file belongs to one client only).</summary>
    internal IReadOnlyList<ConfigWriteResult> ApplyConfig(Guid clientId, IEnumerable<ConfigFileTarget> targets, string token)
    {
        var client = _clients.GetById(clientId);
        if (client is null)
        {
            return [];
        }

        var port = Port;
        var now = _time.GetUtcNow();
        var results = new List<ConfigWriteResult>();
        var written = new List<ClientConfigTarget>();
        foreach (var target in targets)
        {
            var result = _configFiles.Write(target, port, token);
            results.Add(result);
            if (result.Outcome is ConfigOutcome.Written or ConfigOutcome.AlreadyUpToDate)
            {
                written.Add(new ClientConfigTarget(result.Tool.ToString(), result.FilePath, now));
            }

            if (result.Outcome == ConfigOutcome.Written)
            {
                _events.Add(AppEventType.ClientConfigWritten, $"{client.Name}: {result.Tool}");
            }
        }

        if (written.Count > 0)
        {
            foreach (var changed in ConfigTargetBookkeeping.ApplyWrite(_clients.GetAll(), clientId, written))
            {
                _clients.Save(changed);
            }
        }

        Reload();
        return results;
    }

    /// <summary>After a token change: updates the files written before. Entries that are gone are reported, not re-added.</summary>
    internal IReadOnlyList<ConfigWriteResult> RefreshConfig(Guid clientId, string token)
    {
        var client = _clients.GetById(clientId);
        if (client is null)
        {
            return [];
        }

        var port = Port;
        var now = _time.GetUtcNow();
        var results = new List<ConfigWriteResult>();
        var targets = client.ConfigTargets.ToList();
        for (var i = 0; i < targets.Count; i++)
        {
            var result = _configFiles.Refresh(targets[i], port, token);
            results.Add(result);
            if (result.Outcome == ConfigOutcome.Written)
            {
                targets[i] = targets[i] with { WrittenAt = now };
                _events.Add(AppEventType.ClientConfigWritten, $"{client.Name}: {result.Tool}");
            }
        }

        _clients.Save(client with { ConfigTargets = targets });
        Reload();
        return results;
    }

    internal void RequestEdit(ClientItemViewModel item) => EditRequested?.Invoke(this, item);

    internal void RequestShowConfig(ClientItemViewModel item) => ShowConfigRequested?.Invoke(this, item);

    internal void RequestRegenerate(ClientItemViewModel item) => RegenerateRequested?.Invoke(this, item);

    internal void RequestConfigure(ClientItemViewModel item) => ConfigureRequested?.Invoke(this, item);

    internal void RequestDelete(ClientItemViewModel item) => DeleteRequested?.Invoke(this, item);

    public void Dispose()
    {
        _clients.Changed -= OnChanged;
        _connections.Changed -= OnChanged;
        _settings.Changed -= OnChanged;
        _refreshTimer.Stop();
    }

    private void OnChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(Reload);
}

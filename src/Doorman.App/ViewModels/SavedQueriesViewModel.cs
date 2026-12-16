using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.Core;
using Doorman.Gateway;
using Microsoft.UI.Dispatching;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the Consultas salvas screen: the saved-query cards and the create, edit and delete actions. The
/// dialogs belong to the page; it reacts to the events below. Needs an unlocked vault (the SQL is encrypted).
/// </summary>
public sealed partial class SavedQueriesViewModel : ObservableObject, IDisposable
{
    private readonly ISavedQueryRepository _queries;
    private readonly IConnectionRepository _connections;
    private readonly IEventLog _events;
    private readonly TimeProvider _time;
    private readonly DispatcherQueue _dispatcher;

    public SavedQueriesViewModel(
        ISavedQueryRepository queries,
        IConnectionRepository connections,
        IEventLog events,
        TimeProvider time)
    {
        _queries = queries;
        _connections = connections;
        _events = events;
        _time = time;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _queries.Changed += OnChanged;
        _connections.Changed += OnChanged;

        Reload();
    }

    public ObservableCollection<SavedQueryItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <summary>False until at least one connection exists: a saved query belongs to a connection.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoConnections))]
    public partial bool HasConnections { get; set; }

    public bool NoConnections => !HasConnections;

    public event EventHandler<SavedQueryItemViewModel>? EditRequested;

    public event EventHandler<SavedQueryItemViewModel>? DeleteRequested;

    public event EventHandler<SavedQueryItemViewModel>? OpenInConsoleRequested;

    public void Reload()
    {
        IReadOnlyList<SavedQuery> queries;
        try
        {
            queries = _queries.List();
        }
        catch (VaultLockedException)
        {
            return;
        }

        var profiles = _connections.GetAll().ToDictionary(profile => profile.Id);
        var existing = Items.ToDictionary(item => item.Id);
        var next = new List<SavedQueryItemViewModel>();
        foreach (var query in queries)
        {
            profiles.TryGetValue(query.ConnectionId, out var profile);
            if (existing.TryGetValue(query.Id, out var item))
            {
                item.Update(query, profile);
                next.Add(item);
            }
            else
            {
                next.Add(new SavedQueryItemViewModel(this, query, profile));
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
        HasConnections = profiles.Count > 0;
    }

    /// <summary>The connections a query can belong to.</summary>
    public IReadOnlyList<ConnectionProfile> Connections() => _connections.GetAll();

    /// <summary>Names already used by other queries, for the duplicate check of the editor.</summary>
    public IReadOnlyCollection<string> NamesExcept(Guid? id) =>
        _queries.List().Where(query => query.Id != id).Select(query => query.Name).ToArray();

    public SavedQuery? Find(Guid id) => _queries.List().FirstOrDefault(query => query.Id == id);

    /// <summary>
    /// Creates the query, or updates the one with <paramref name="id"/>. Approval is skipped only when the editor
    /// says so, and then the hash of the SQL being saved is recorded: that is what makes a later change of the SQL
    /// end the waiver until it is switched on again.
    /// </summary>
    public void Save(Guid? id, SavedQueryEditorResult result)
    {
        var now = _time.GetUtcNow();
        var existing = id is null ? null : Find(id.Value);
        var query = new SavedQuery
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            Name = result.Name,
            Description = result.Description,
            ConnectionId = result.ConnectionId,
            Sql = result.Sql,
            Parameters = result.Parameters,
            SkipApproval = result.SkipApproval,
            ApprovedSqlHash = result.SkipApproval ? SavedQueryBinder.HashSql(result.Sql) : null,
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now,
        };
        _queries.Save(query);
        _events.Add(AppEventType.SavedQueryChanged, query.Name);
        Reload();
    }

    public void Delete(SavedQueryItemViewModel item)
    {
        _queries.Delete(item.Id);
        _events.Add(AppEventType.SavedQueryChanged, item.Name);
        Reload();
    }

    internal void RequestEdit(SavedQueryItemViewModel item) => EditRequested?.Invoke(this, item);

    internal void RequestDelete(SavedQueryItemViewModel item) => DeleteRequested?.Invoke(this, item);

    internal void RequestOpenInConsole(SavedQueryItemViewModel item) => OpenInConsoleRequested?.Invoke(this, item);

    public void Dispose()
    {
        _queries.Changed -= OnChanged;
        _connections.Changed -= OnChanged;
    }

    private void OnChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(Reload);
}

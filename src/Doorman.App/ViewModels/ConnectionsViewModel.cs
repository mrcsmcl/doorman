using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the Conexões screen: the connection cards, the "Ativa" switch and "Ativar por", duplicate
/// and delete. Navigation to the editor and the delete confirmation belong to the page (events below).
/// </summary>
public sealed partial class ConnectionsViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromSeconds(30);

    private readonly IConnectionRepository _connections;
    private readonly IEventLog _events;
    private readonly TimeProvider _time;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _expiryTimer;

    public ConnectionsViewModel(IConnectionRepository connections, IEventLog events, TimeProvider time)
    {
        _connections = connections;
        _events = events;
        _time = time;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _connections.Changed += OnRepositoryChanged;

        // "Ativar por" expires with time alone, so the cards are refreshed periodically.
        _expiryTimer = _dispatcher.CreateTimer();
        _expiryTimer.Interval = ExpiryInterval;
        _expiryTimer.Tick += (_, _) => Reload();
        _expiryTimer.Start();

        Reload();
    }

    public ObservableCollection<ConnectionItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <summary>Result of the last export or import, shown in an InfoBar above the cards.</summary>
    [ObservableProperty]
    public partial bool HasResult { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity ResultSeverity { get; set; } = InfoBarSeverity.Success;

    [ObservableProperty]
    public partial string ResultText { get; set; } = "";

    /// <summary>Technical text from a failed operation (English), shown small under the message.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResultDetail))]
    public partial string ResultDetail { get; set; } = "";

    public bool HasResultDetail => ResultDetail.Length > 0;

    public void ShowResult(InfoBarSeverity severity, string text, string detail = "")
    {
        ResultSeverity = severity;
        ResultText = text;
        ResultDetail = detail;
        HasResult = true;
    }

    /// <summary>Raised when the user asks to edit a card; the page opens the editor.</summary>
    public event EventHandler<ConnectionItemViewModel>? EditRequested;

    /// <summary>Raised when the user asks to delete a card; the page confirms and then calls <see cref="Delete"/>.</summary>
    public event EventHandler<ConnectionItemViewModel>? DeleteRequested;

    public void Reload()
    {
        var now = _time.GetUtcNow();
        var existing = Items.ToDictionary(item => item.Id);
        var next = new List<ConnectionItemViewModel>();
        foreach (var profile in _connections.GetAll())
        {
            if (existing.TryGetValue(profile.Id, out var item))
            {
                item.Update(profile, now);
                next.Add(item);
            }
            else
            {
                next.Add(new ConnectionItemViewModel(this, profile, now));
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
    }

    /// <summary>The "Ativa" switch. Turning it off also clears any "Ativar por" limit.</summary>
    public void SetActive(ConnectionItemViewModel item, bool active)
    {
        if (item.IsActive == active)
        {
            return;
        }

        var profile = _connections.GetById(item.Id);
        if (profile is null)
        {
            return;
        }

        _connections.Save(profile with { IsEnabled = active, EnabledUntil = null, UpdatedAt = _time.GetUtcNow() });
        _events.Add(active ? AppEventType.ConnectionEnabled : AppEventType.ConnectionDisabled, profile.Name);
        Reload();
    }

    /// <summary>"Ativar por": turns the connection on until the chosen moment, or until it is switched off.</summary>
    public void Activate(ConnectionItemViewModel item, ActivationOption option)
    {
        var profile = _connections.GetById(item.Id);
        if (profile is null)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var until = option switch
        {
            ActivationOption.OneHour => now.AddHours(1),
            ActivationOption.FourHours => now.AddHours(4),
            ActivationOption.EndOfDay => NextLocalMidnight(now),
            _ => (DateTimeOffset?)null,
        };

        _connections.Save(profile with { IsEnabled = true, EnabledUntil = until, UpdatedAt = now });
        _events.Add(AppEventType.ConnectionEnabled, profile.Name);
        Reload();
    }

    /// <summary>Copies the connection as a disabled one: same encrypted password, new Id.</summary>
    public void Duplicate(ConnectionItemViewModel item)
    {
        var source = _connections.GetById(item.Id);
        if (source is null)
        {
            return;
        }

        var name = FreeCopyName(source.Name);
        var now = _time.GetUtcNow();
        _connections.Save(source with
        {
            Id = Guid.NewGuid(),
            Name = name,
            IsEnabled = false,
            EnabledUntil = null,
            LastUsedAt = null,
            CreatedAt = now,
            UpdatedAt = now,
        });
        _events.Add(AppEventType.ConnectionCreated, name);
        Reload();
    }

    public void Delete(ConnectionItemViewModel item)
    {
        _connections.Delete(item.Id);
        _events.Add(AppEventType.ConnectionDeleted, item.Name);
        Reload();
    }

    internal void RequestEdit(ConnectionItemViewModel item) => EditRequested?.Invoke(this, item);

    internal void RequestDelete(ConnectionItemViewModel item) => DeleteRequested?.Invoke(this, item);

    public void Dispose()
    {
        _connections.Changed -= OnRepositoryChanged;
        _expiryTimer.Stop();
    }

    private void OnRepositoryChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(Reload);

    private string FreeCopyName(string sourceName)
    {
        var name = Loc.Format("Connections", "DuplicateName", sourceName);
        for (var number = 2; _connections.GetByName(name) is not null; number++)
        {
            name = Loc.Format("Connections", "DuplicateNameNumbered", sourceName, number);
        }

        return name;
    }

    private static DateTimeOffset NextLocalMidnight(DateTimeOffset now)
    {
        var midnight = now.ToLocalTime().Date.AddDays(1);
        return new DateTimeOffset(midnight, TimeZoneInfo.Local.GetUtcOffset(midnight));
    }
}

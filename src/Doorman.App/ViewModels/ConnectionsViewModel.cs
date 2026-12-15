using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Security;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the Conexões screen: the connection cards, search and filters, "Testar conexão", the "Ativa" switch
/// and "Ativar por", duplicate, "Copiar senha" and delete, and selection mode with its bulk actions. Navigation to the
/// editor, the export dialogs, the re-authentication and the delete confirmations belong to the page (events below).
/// </summary>
public sealed partial class ConnectionsViewModel : ObservableObject, IDisposable
{
    /// <summary>Connection tests running at the same time; the card menu and the bulk "Testar" share the slots.</summary>
    private const int MaxParallelTests = 4;

    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromSeconds(30);

    private static readonly EnvironmentKind[] EnvironmentOrder =
        [EnvironmentKind.Development, EnvironmentKind.Staging, EnvironmentKind.Production];

    private readonly IConnectionRepository _connections;
    private readonly IEventLog _events;
    private readonly TimeProvider _time;
    private readonly ConnectionChecker _checker;
    private readonly PasswordClipboard _passwordClipboard;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _expiryTimer;
    private readonly SemaphoreSlim _testSlots = new(MaxParallelTests);

    // Cancelled when the page is left, which stops the tests still waiting or running. Never disposed: tests that
    // are finishing may still read its token.
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Every connection, in repository order. <see cref="Items"/> holds the ones the filter shows.</summary>
    private readonly List<ConnectionItemViewModel> _all = [];

    private bool _changingSelection;

    public ConnectionsViewModel(
        IConnectionRepository connections,
        IEventLog events,
        TimeProvider time,
        IDatabaseProviderFactory providers,
        IVault vault,
        PasswordClipboard passwordClipboard)
    {
        _connections = connections;
        _events = events;
        _time = time;
        _checker = new ConnectionChecker(providers, vault);
        _passwordClipboard = passwordClipboard;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        EnvironmentOptions.Add(new FilterOption<EnvironmentKind?>(null, Loc.Get("Connections", "FilterAllEnvironments")));
        foreach (var environment in EnvironmentOrder)
        {
            EnvironmentOptions.Add(new FilterOption<EnvironmentKind?>(environment, Loc.Enum(environment)));
        }

        // Only kinds with a registered provider, in enum order (same rule as the editor).
        KindOptions.Add(new FilterOption<DatabaseKind?>(null, Loc.Get("Connections", "FilterAllKinds")));
        foreach (var kind in Enum.GetValues<DatabaseKind>().Where(kind => providers.SupportedKinds.Contains(kind)))
        {
            KindOptions.Add(new FilterOption<DatabaseKind?>(kind, Loc.Enum(kind)));
        }

        StateOptions.Add(new FilterOption<bool?>(null, Loc.Get("Connections", "FilterAllStates")));
        StateOptions.Add(new FilterOption<bool?>(true, Loc.Get("Connections", "FilterActive")));
        StateOptions.Add(new FilterOption<bool?>(false, Loc.Get("Connections", "FilterInactive")));
        SelectedEnvironment = EnvironmentOptions[0];
        SelectedKind = KindOptions[0];
        SelectedState = StateOptions[0];

        _connections.Changed += OnRepositoryChanged;

        // "Ativar por" expires with time alone, so the cards are refreshed periodically.
        _expiryTimer = _dispatcher.CreateTimer();
        _expiryTimer.Interval = ExpiryInterval;
        _expiryTimer.Tick += (_, _) => Reload();
        _expiryTimer.Start();

        Reload();
    }

    /// <summary>The cards the search and filters let through.</summary>
    public ObservableCollection<ConnectionItemViewModel> Items { get; } = [];

    /// <summary>No connection at all (not merely none matching the filter).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnections))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectionCommand))]
    public partial bool IsEmpty { get; set; }

    public bool HasConnections => !IsEmpty;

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

    // ===== Search and filters =====

    public ObservableCollection<FilterOption<EnvironmentKind?>> EnvironmentOptions { get; } = [];

    public ObservableCollection<FilterOption<DatabaseKind?>> KindOptions { get; } = [];

    public ObservableCollection<FilterOption<bool?>> StateOptions { get; } = [];

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial FilterOption<EnvironmentKind?>? SelectedEnvironment { get; set; }

    [ObservableProperty]
    public partial FilterOption<DatabaseKind?>? SelectedKind { get; set; }

    [ObservableProperty]
    public partial FilterOption<bool?>? SelectedState { get; set; }

    /// <summary>There are connections, but the search and filters hide all of them.</summary>
    [ObservableProperty]
    public partial bool HasNoMatches { get; set; }

    /// <summary>"2 de 5 conexões" while something is filtered; empty otherwise.</summary>
    [ObservableProperty]
    public partial string CountText { get; set; } = "";

    // ===== Selection mode =====

    /// <summary>Check boxes on the cards and the selection bar in place of the top buttons.</summary>
    [ObservableProperty]
    public partial bool IsSelectionMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectionText))]
    [NotifyCanExecuteChangedFor(
        nameof(TestSelectedCommand),
        nameof(ActivateSelectedOneHourCommand),
        nameof(ActivateSelectedFourHoursCommand),
        nameof(ActivateSelectedEndOfDayCommand),
        nameof(ActivateSelectedUntilOffCommand),
        nameof(DeactivateSelectedCommand),
        nameof(ExportSelectedCommand),
        nameof(ExportSelectedJsonCommand),
        nameof(DeleteSelectedCommand))]
    public partial int SelectedCount { get; set; }

    public bool HasSelection => SelectedCount > 0;

    /// <summary>"Nenhuma selecionada", "1 selecionada", "3 selecionadas".</summary>
    public string SelectionText => SelectedCount switch
    {
        0 => Loc.Get("Connections", "SelectionNone"),
        1 => Loc.Get("Connections", "SelectionOne"),
        _ => Loc.Format("Connections", "SelectionMany", SelectedCount),
    };

    /// <summary>"Selecionar tudo": checked when every card shown is selected, indeterminate when only some are.</summary>
    public bool? SelectAllState
    {
        get
        {
            var selected = Items.Count(item => item.IsSelected);
            if (selected == 0)
            {
                return false;
            }

            return selected == Items.Count ? true : null;
        }
    }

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

    /// <summary>Bulk "Exportar": the page opens the export dialog with only these connections ticked.</summary>
    public event EventHandler<IReadOnlyList<Guid>>? ExportSelectedRequested;

    /// <summary>Bulk "Exportar" → JSON: the page opens the JSON export dialog with only these connections ticked.</summary>
    public event EventHandler<IReadOnlyList<Guid>>? ExportSelectedJsonRequested;

    /// <summary>
    /// "Copiar senha" and "Copiar senha de gravação": the page asks for the master password (or a confirmation), then
    /// calls <see cref="CopyPasswordAsync"/>.
    /// </summary>
    public event EventHandler<CopyPasswordRequest>? CopyPasswordRequested;

    /// <summary>Bulk "Excluir": the page confirms once and then calls <see cref="Delete"/> for each card.</summary>
    public event EventHandler<IReadOnlyList<ConnectionItemViewModel>>? DeleteSelectedRequested;

    public void Reload()
    {
        var now = _time.GetUtcNow();
        var existing = _all.ToDictionary(item => item.Id);
        var next = new List<ConnectionItemViewModel>();
        foreach (var profile in _connections.GetAll())
        {
            if (existing.TryGetValue(profile.Id, out var item))
            {
                item.Update(profile, now);
            }
            else
            {
                item = new ConnectionItemViewModel(this, profile, now) { IsSelectionMode = IsSelectionMode };
            }

            next.Add(item);
        }

        _all.Clear();
        _all.AddRange(next);
        IsEmpty = _all.Count == 0;
        if (IsEmpty)
        {
            IsSelectionMode = false;
        }

        ApplyFilter(now);
    }

    /// <summary>The "Ativa" switch. Turning it off also clears any "Ativar por" limit.</summary>
    public void SetActive(ConnectionItemViewModel item, bool active)
    {
        if (SaveActive(item, active))
        {
            Reload();
        }
    }

    /// <summary>"Ativar por": turns the connection on until the chosen moment, or until it is switched off.</summary>
    public void Activate(ConnectionItemViewModel item, ActivationOption option)
    {
        SaveActivation(item, option);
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

    /// <summary>"Testar conexão" with the saved password. The result (or the failure) lands on the card.</summary>
    internal void Test(ConnectionItemViewModel item) => _ = TestAsync(item);

    internal void RequestEdit(ConnectionItemViewModel item) => EditRequested?.Invoke(this, item);

    internal void RequestDelete(ConnectionItemViewModel item) => DeleteRequested?.Invoke(this, item);

    internal void RequestCopyPassword(ConnectionItemViewModel item, bool writeUser) =>
        CopyPasswordRequested?.Invoke(this, new CopyPasswordRequest(item, writeUser));

    /// <summary>
    /// Copies the saved password (read again from the repository) of the main user, or of the user for writes, with the
    /// grant the page obtained. The clipboard is cleared after 30 seconds if it still holds it; the result shows in the
    /// InfoBar, never the password.
    /// </summary>
    public async Task CopyPasswordAsync(ConnectionItemViewModel item, bool writeUser, PlaintextGrant grant)
    {
        var profile = _connections.GetById(item.Id);
        if (profile is null)
        {
            return;
        }

        try
        {
            var copied = writeUser
                ? await _passwordClipboard.CopyWriteAsync(profile, grant)
                : await _passwordClipboard.CopyAsync(profile, grant);
            if (copied)
            {
                ShowResult(
                    InfoBarSeverity.Success,
                    Loc.Format(
                        "Connections",
                        writeUser ? "CopyWritePasswordDone" : "CopyPasswordDone",
                        profile.Name,
                        (int)PasswordClipboard.ClearAfter.TotalSeconds));
            }
            else
            {
                ShowResult(InfoBarSeverity.Error, Loc.Get("Connections", "CopyPasswordFailed"));
            }
        }
        catch (CryptographicException)
        {
            ShowResult(InfoBarSeverity.Error, Loc.Get("Connections", "CopyPasswordUnreadable"));
        }
        catch (VaultLockedException)
        {
            // The vault locked meanwhile, which also leaves this screen.
        }
    }

    internal void OnItemSelectionChanged()
    {
        if (!_changingSelection)
        {
            UpdateSelection();
        }
    }

    public void Dispose()
    {
        _connections.Changed -= OnRepositoryChanged;
        _expiryTimer.Stop();
        _lifetime.Cancel();
    }

    [RelayCommand(CanExecute = nameof(HasConnections))]
    private void StartSelection() => IsSelectionMode = true;

    /// <summary>"Cancelar" or Esc: leaves selection mode and clears the selection.</summary>
    [RelayCommand]
    private void CancelSelection() => IsSelectionMode = false;

    /// <summary>Selects every card the filter shows, or clears them when all are already selected.</summary>
    [RelayCommand]
    private void ToggleSelectAll()
    {
        SetSelected(Items, SelectAllState != true);

        // Always tell the check box: it has already toggled itself, possibly to the wrong state.
        OnPropertyChanged(nameof(SelectAllState));
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void TestSelected()
    {
        foreach (var item in SelectedItems())
        {
            Test(item);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ActivateSelectedOneHour() => ActivateSelected(ActivationOption.OneHour);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ActivateSelectedFourHours() => ActivateSelected(ActivationOption.FourHours);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ActivateSelectedEndOfDay() => ActivateSelected(ActivationOption.EndOfDay);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ActivateSelectedUntilOff() => ActivateSelected(ActivationOption.UntilOff);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void DeactivateSelected()
    {
        foreach (var item in SelectedItems())
        {
            SaveActive(item, active: false);
        }

        Reload();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ExportSelected() =>
        ExportSelectedRequested?.Invoke(this, SelectedItems().Select(item => item.Id).ToList());

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ExportSelectedJson() =>
        ExportSelectedJsonRequested?.Invoke(this, SelectedItems().Select(item => item.Id).ToList());

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void DeleteSelected() => DeleteSelectedRequested?.Invoke(this, SelectedItems());

    partial void OnIsSelectionModeChanged(bool value)
    {
        _changingSelection = true;
        foreach (var item in _all)
        {
            item.IsSelectionMode = value;
            if (!value)
            {
                item.IsSelected = false;
            }
        }

        _changingSelection = false;
        UpdateSelection();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter(_time.GetUtcNow());

    partial void OnSelectedEnvironmentChanged(FilterOption<EnvironmentKind?>? value) => ApplyFilter(_time.GetUtcNow());

    partial void OnSelectedKindChanged(FilterOption<DatabaseKind?>? value) => ApplyFilter(_time.GetUtcNow());

    partial void OnSelectedStateChanged(FilterOption<bool?>? value) => ApplyFilter(_time.GetUtcNow());

    private void ActivateSelected(ActivationOption option)
    {
        foreach (var item in SelectedItems())
        {
            SaveActivation(item, option);
        }

        Reload();
    }

    /// <summary>Saves the "Ativa" state. False when nothing changed.</summary>
    private bool SaveActive(ConnectionItemViewModel item, bool active)
    {
        if (item.IsActive == active)
        {
            return false;
        }

        var profile = _connections.GetById(item.Id);
        if (profile is null)
        {
            return false;
        }

        _connections.Save(profile with { IsEnabled = active, EnabledUntil = null, UpdatedAt = _time.GetUtcNow() });
        _events.Add(active ? AppEventType.ConnectionEnabled : AppEventType.ConnectionDisabled, profile.Name);
        return true;
    }

    private void SaveActivation(ConnectionItemViewModel item, ActivationOption option)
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
    }

    private async Task TestAsync(ConnectionItemViewModel item)
    {
        if (item.IsTesting || _lifetime.IsCancellationRequested)
        {
            return;
        }

        var profile = _connections.GetById(item.Id);
        if (profile is null)
        {
            return;
        }

        var version = item.BeginTest();
        var cancellation = _lifetime.Token;
        try
        {
            await _testSlots.WaitAsync(cancellation);
            try
            {
                // Off the UI thread: drivers may block while resolving the host. The result comes back here.
                var report = await Task.Run(() => RunTestAsync(profile, cancellation), cancellation);
                item.CompleteTest(version, report.Succeeded, report.Text, report.Detail);
            }
            finally
            {
                _testSlots.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or VaultLockedException)
        {
            // The screen was left, or the vault locked (which also leaves it): nobody is waiting for the result.
            item.AbandonTest(version);
        }
        catch (Exception ex)
        {
            // Nothing else is expected (the checker turns driver errors into text), but the card must not spin forever.
            item.CompleteTest(version, false, Loc.Format("Connections", "TestCardFailed", FirstLine(ex.Message)), ex.Message);
        }
    }

    private async Task<TestReport> RunTestAsync(ConnectionProfile profile, CancellationToken cancellation)
    {
        string? password;
        try
        {
            password = _checker.ResolvePassword(profile, typed: null);
        }
        catch (CryptographicException)
        {
            return TestReport.Failure(Loc.Get("Connections", "SavedPasswordUnreadable"), null);
        }

        var started = Stopwatch.GetTimestamp();
        var outcome = await _checker.TestAsync(profile, password, cancellation);
        var elapsed = Stopwatch.GetElapsedTime(started);

        if (outcome.Error is null)
        {
            var milliseconds = ((long)elapsed.TotalMilliseconds).ToString("N0", Formatting.Culture);
            return new TestReport(
                true,
                Loc.Format("Connections", "TestCardOk", milliseconds),
                Loc.Format("Connections", "TestOk", outcome.Value));
        }

        return outcome.TimedOut
            ? new TestReport(false, outcome.Error, null)
            : TestReport.Failure(FirstLine(outcome.Error), outcome.Error);
    }

    private static string FirstLine(string text)
    {
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end];
    }

    private List<ConnectionItemViewModel> SelectedItems() => Items.Where(item => item.IsSelected).ToList();

    private void SetSelected(IEnumerable<ConnectionItemViewModel> items, bool selected)
    {
        _changingSelection = true;
        foreach (var item in items)
        {
            item.IsSelected = selected;
        }

        _changingSelection = false;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        SelectedCount = _all.Count(item => item.IsSelected);
        OnPropertyChanged(nameof(SelectAllState));
    }

    private ConnectionFilter CurrentFilter() => new()
    {
        Query = SearchText ?? "",
        Environment = SelectedEnvironment?.Value,
        Kind = SelectedKind?.Value,
        Active = SelectedState?.Value,
    };

    private void ApplyFilter(DateTimeOffset now)
    {
        var filter = CurrentFilter();
        var visible = _all.Where(item => ConnectionSearch.Matches(item.Profile, filter, now)).ToList();

        // A card the filter hides leaves the selection, so no bulk action reaches what is not on screen.
        var shown = visible.ToHashSet();
        _changingSelection = true;
        foreach (var item in _all.Where(item => item.IsSelected && !shown.Contains(item)))
        {
            item.IsSelected = false;
        }

        _changingSelection = false;

        SyncVisible(visible);
        HasNoMatches = _all.Count > 0 && visible.Count == 0;
        CountText = filter.IsEmpty || _all.Count == 0
            ? ""
            : Loc.Format("Connections", "FilterCount", visible.Count, _all.Count);
        UpdateSelection();
    }

    /// <summary>Removes and inserts only what changed, so the cards that stay keep their state and do not flicker.</summary>
    private void SyncVisible(List<ConnectionItemViewModel> visible)
    {
        var keep = visible.ToHashSet();
        for (var index = Items.Count - 1; index >= 0; index--)
        {
            if (!keep.Contains(Items[index]))
            {
                Items.RemoveAt(index);
            }
        }

        for (var index = 0; index < visible.Count; index++)
        {
            if (index < Items.Count && ReferenceEquals(Items[index], visible[index]))
            {
                continue;
            }

            var current = Items.IndexOf(visible[index]);
            if (current >= 0)
            {
                Items.Move(current, index);
            }
            else
            {
                Items.Insert(index, visible[index]);
            }
        }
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

    /// <summary>What a test shows on the card: the line itself and the tooltip.</summary>
    private sealed record TestReport(bool Succeeded, string Text, string? Detail)
    {
        public static TestReport Failure(string reason, string? detail) =>
            new(false, Loc.Format("Connections", "TestCardFailed", reason), detail);
    }
}

/// <summary>"Copiar senha" (main user) or "Copiar senha de gravação" (user for writes) on a card.</summary>
public sealed record CopyPasswordRequest(ConnectionItemViewModel Item, bool WriteUser);

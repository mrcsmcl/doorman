using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the Permissões screen: the connection picker, the read rule, one card per SqlPermission,
/// the production warning and the privilege check. Every change is saved at once.
/// </summary>
public sealed partial class PermissionsViewModel : ObservableObject, IDisposable
{
    /// <summary>Row limit suggested when the user turns the limit on.</summary>
    private const double DefaultEstimateLimit = 100_000;

    private static readonly EstimateFailureAction[] EstimateFailureOrder =
        [EstimateFailureAction.Run, EstimateFailureAction.AskApproval];

    private readonly IConnectionRepository _connections;
    private readonly IEventLog _events;
    private readonly ConnectionChecker _checker;
    private readonly TimeProvider _time;
    private readonly DispatcherQueue _dispatcher;
    private ConnectionProfile? _profile;
    private bool _loading;
    private bool _suppressSelection;

    public PermissionsViewModel(
        IConnectionRepository connections,
        IEventLog events,
        IVault vault,
        IDatabaseProviderFactory providers,
        TimeProvider time)
    {
        _connections = connections;
        _events = events;
        _time = time;
        _checker = new ConnectionChecker(providers, vault);
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _connections.Changed += OnRepositoryChanged;
        RefreshConnectionOptions(null);
    }

    public ObservableCollection<ConnectionOption> ConnectionOptions { get; } = [];

    public ObservableCollection<PermissionItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool HasConnections { get; set; }

    /// <summary>The connection whose permissions are shown. Changing it loads its cards.</summary>
    [ObservableProperty]
    public partial ConnectionOption? SelectedConnection { get; set; }

    [ObservableProperty]
    public partial bool IsProduction { get; set; }

    [ObservableProperty]
    public partial bool ShowProductionWarning { get; set; }

    [ObservableProperty]
    public partial bool RequireApprovalForReads { get; set; }

    /// <summary>Runs approved writes first and asks with the affected rows (phase 3e). Rows stay locked until the answer.</summary>
    [ObservableProperty]
    public partial bool PreviewWritesBeforeApproval { get; set; }

    /// <summary>Reads estimated above <see cref="EstimateLimit"/> rows wait for approval.</summary>
    [ObservableProperty]
    public partial bool LimitEstimatedRows { get; set; }

    [ObservableProperty]
    public partial double EstimateLimit { get; set; } = DefaultEstimateLimit;

    /// <summary>Position in <see cref="EstimateFailureTexts"/>.</summary>
    [ObservableProperty]
    public partial int EstimateFailureIndex { get; set; }

    public IReadOnlyList<string> EstimateFailureTexts { get; } =
        EstimateFailureOrder.Select(action => Loc.Enum(action)).ToArray();

    [ObservableProperty]
    public partial bool HasResult { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity ResultSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string ResultText { get; set; } = "";

    [ObservableProperty]
    public partial string CheckedAtText { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(VerifyPrivilegesCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>Connections other than the selected one, for "Copiar de outra conexão".</summary>
    public IReadOnlyList<ConnectionOption> OtherConnections() =>
        ConnectionOptions.Where(option => option.Id != _profile?.Id).ToArray();

    partial void OnSelectedConnectionChanged(ConnectionOption? value)
    {
        if (!_suppressSelection)
        {
            Load(value?.Id);
        }
    }

    partial void OnRequireApprovalForReadsChanged(bool value)
    {
        if (!_loading)
        {
            Persist();
        }
    }

    partial void OnPreviewWritesBeforeApprovalChanged(bool value)
    {
        if (!_loading)
        {
            Persist();
        }
    }

    partial void OnLimitEstimatedRowsChanged(bool value)
    {
        if (!_loading)
        {
            Persist();
        }
    }

    partial void OnEstimateLimitChanged(double value)
    {
        if (_loading)
        {
            return;
        }

        if (double.IsNaN(value))
        {
            // The box was cleared: put the saved limit back, once the box is done raising this change.
            _dispatcher.TryEnqueue(() => LoadEstimateLimit(_profile?.Rules));
            return;
        }

        Persist();
    }

    partial void OnEstimateFailureIndexChanged(int value)
    {
        if (!_loading && value >= 0)
        {
            Persist();
        }
    }

    private bool CanVerify() => !IsBusy && _profile is not null;

    [RelayCommand(CanExecute = nameof(CanVerify))]
    private async Task VerifyPrivilegesAsync()
    {
        var profile = _profile;
        if (profile is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            // The main user and, when the connection has one, the user for writes.
            var (main, write) = await _checker.PrivilegesOfUsersAsync(profile, null, null);
            var (severity, text) = PrivilegeSummary.Describe(main, write);
            ShowResult(severity, text);
            CheckedAtText = Loc.Format("Permissions", "PrivilegeCheckedAt", _time.GetLocalNow().ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>"Copiar de outra conexão": takes the other connection's permissions (not its read rule).</summary>
    public void CopyFrom(ConnectionOption source)
    {
        var other = _connections.GetById(source.Id);
        if (other is null)
        {
            return;
        }

        ApplyToItems(other.Permissions);
        Persist();
    }

    /// <summary>"Bloquear tudo": every permission back to read-only (confirmed by the page).</summary>
    public void BlockAll()
    {
        ApplyToItems(PermissionSet.ReadOnly);
        Persist();
    }

    public void Dispose()
    {
        _connections.Changed -= OnRepositoryChanged;
    }

    private void OnRepositoryChanged(object? sender, EventArgs e) =>
        _dispatcher.TryEnqueue(() => RefreshConnectionOptions(_profile?.Id));

    private void RefreshConnectionOptions(Guid? keepId)
    {
        var options = _connections.GetAll().Select(profile => new ConnectionOption(profile)).ToList();

        // Replacing the list must not reload the cards of the same connection.
        _suppressSelection = true;
        try
        {
            ConnectionOptions.Clear();
            foreach (var option in options)
            {
                ConnectionOptions.Add(option);
            }

            HasConnections = options.Count > 0;
            var selectId = keepId ?? _profile?.Id;
            var selected = options.FirstOrDefault(option => option.Id == selectId) ?? options.FirstOrDefault();
            SelectedConnection = selected;
            if (selected is null)
            {
                Load(null);
            }
            else if (_profile is null || selected.Id != _profile.Id)
            {
                Load(selected.Id);
            }
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void Load(Guid? id)
    {
        _profile = id is null ? null : _connections.GetById(id.Value);
        _loading = true;
        try
        {
            Items.Clear();
            foreach (var permission in Enum.GetValues<SqlPermission>())
            {
                var item = new PermissionItemViewModel(permission, OnItemChanged);
                item.Load(_profile?.Permissions.Get(permission) ?? PermissionRule.Denied);
                Items.Add(item);
            }

            RequireApprovalForReads = _profile?.Rules.RequireApprovalForReads ?? false;
            PreviewWritesBeforeApproval = _profile?.Rules.PreviewWritesBeforeApproval ?? false;
            LimitEstimatedRows = _profile?.Rules.MaxEstimatedRows is not null;
            LoadEstimateLimit(_profile?.Rules);
            EstimateFailureIndex = Math.Max(
                0, Array.IndexOf(EstimateFailureOrder, _profile?.Rules.EstimateFailureAction ?? EstimateFailureAction.Run));
            IsProduction = _profile?.Environment == EnvironmentKind.Production;
        }
        finally
        {
            _loading = false;
        }

        HasResult = false;
        CheckedAtText = "";
        RefreshWarning();
        VerifyPrivilegesCommand.NotifyCanExecuteChanged();
    }

    private void LoadEstimateLimit(ConnectionRules? rules)
    {
        var wasLoading = _loading;
        _loading = true;
        try
        {
            EstimateLimit = rules?.MaxEstimatedRows ?? DefaultEstimateLimit;
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    /// <summary>The limit to save: null when off, the saved one while the box is empty.</summary>
    private long? EstimateLimitToSave(ConnectionRules saved)
    {
        if (!LimitEstimatedRows)
        {
            return null;
        }

        if (double.IsNaN(EstimateLimit))
        {
            return saved.MaxEstimatedRows ?? (long)DefaultEstimateLimit;
        }

        return EstimateLimit >= long.MaxValue ? long.MaxValue : (long)Math.Round(Math.Max(0, EstimateLimit));
    }

    private void ApplyToItems(PermissionSet set)
    {
        _loading = true;
        try
        {
            foreach (var item in Items)
            {
                item.Load(set.Get(item.Permission));
            }
        }
        finally
        {
            _loading = false;
        }

        RefreshWarning();
    }

    private void OnItemChanged()
    {
        if (!_loading)
        {
            Persist();
        }
    }

    private void Persist()
    {
        // Read the connection again: its enable state may have changed on the Conexões screen.
        var current = _profile is null ? null : _connections.GetById(_profile.Id);
        if (current is null)
        {
            return;
        }

        var rules = new Dictionary<SqlPermission, PermissionRule>();
        foreach (var item in Items)
        {
            rules[item.Permission] = item.ToRule();
        }

        var updated = current with
        {
            Permissions = new PermissionSet { Rules = rules },
            Rules = current.Rules with
            {
                RequireApprovalForReads = RequireApprovalForReads,
                PreviewWritesBeforeApproval = PreviewWritesBeforeApproval,
                MaxEstimatedRows = EstimateLimitToSave(current.Rules),
                EstimateFailureAction = EstimateFailureIndex >= 0
                    ? EstimateFailureOrder[EstimateFailureIndex]
                    : current.Rules.EstimateFailureAction,
            },
            UpdatedAt = _time.GetUtcNow(),
        };
        _connections.Save(updated);
        _events.Add(AppEventType.PermissionsChanged, updated.Name);
        _profile = updated;
        RefreshWarning();
    }

    private void RefreshWarning() =>
        ShowProductionWarning = IsProduction && Items.Any(item => item.IsAllowed && !item.RequiresApproval);

    private void ShowResult(InfoBarSeverity severity, string text)
    {
        ResultSeverity = severity;
        ResultText = text;
        HasResult = true;
    }
}

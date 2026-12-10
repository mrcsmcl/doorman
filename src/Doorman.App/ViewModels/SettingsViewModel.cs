using System.Diagnostics;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Updates;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

namespace Doorman.App.ViewModels;

/// <summary>A value and its label for a ComboBox on the Settings screen.</summary>
public sealed record SettingChoice(int Value, string Text);

/// <summary>The new master password and, when the vault already has one, the current one.</summary>
public sealed record MasterPasswordChange(string? Current, string New);

/// <summary>Dialogs the Settings screen needs. The page implements it, because only the page has the XamlRoot.</summary>
public interface ISettingsPrompts
{
    /// <summary>True when the person confirms.</summary>
    Task<bool> ConfirmAsync(string title, string text, string confirmText);

    /// <summary>Null when the person cancels.</summary>
    Task<MasterPasswordChange?> ChangeMasterPasswordAsync(bool requireCurrent, string title, string confirmText);
}

/// <summary>
/// State of the Configurações screen. Every change is saved at once (ISettingsStore: Load, change one field, Save) and
/// recorded as SettingsChanged with the setting name as subject. Dialogs are asked through <see cref="Prompts"/>.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    public const int MinimumPort = 1024;
    public const int MaximumPort = 65535;
    public const int MinimumPasswordLength = 8;

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "Doorman";

    private readonly ISettingsStore _settings;
    private readonly IVault _vault;
    private readonly IMcpServer _server;
    private readonly IHistoryRepository _history;
    private readonly IEventLog _events;
    private readonly ThemeService _theme;
    private readonly UpdateService _updates;
    private readonly DispatcherQueue _dispatcher;
    private readonly EventHandler _serverChanged;
    private bool _loading;
    private int _savedPort;

    public SettingsViewModel(
        ISettingsStore settings,
        IVault vault,
        IMcpServer server,
        IHistoryRepository history,
        IEventLog events,
        ThemeService theme,
        UpdateService updates)
    {
        _settings = settings;
        _vault = vault;
        _server = server;
        _history = history;
        _events = events;
        _theme = theme;
        _updates = updates;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _serverChanged = (_, _) => _dispatcher.TryEnqueue(RefreshServer);
        _server.StateChanged += _serverChanged;

        // Explicit arrays: collection expressions typed as IReadOnlyList are flagged by CsWinRT (CsWinRT1032).
        AutoLockChoices = new SettingChoice[]
        {
            new(0, Loc.Get("Settings", "ChoiceNever")),
            new(5, Minutes(5)),
            new(15, Minutes(15)),
            new(30, Minutes(30)),
            new(60, Minutes(60)),
        };
        ApprovalTimeoutChoices = new SettingChoice[]
        {
            new(60, Minutes(1)),
            new(120, Minutes(2)),
            new(300, Minutes(5)),
        };
        RetentionChoices = new SettingChoice[]
        {
            new(30, Loc.Format("Settings", "DaysCount", 30)),
            new(90, Loc.Format("Settings", "DaysCount", 90)),
            new(180, Loc.Format("Settings", "DaysCount", 180)),
            new(365, Loc.Format("Settings", "DaysCount", 365)),
            new(0, Loc.Get("Settings", "ChoiceForever")),
        };

        Load();
    }

    /// <summary>Dialog host, set by the page right after it is created.</summary>
    public ISettingsPrompts? Prompts { get; set; }

    public IReadOnlyList<SettingChoice> AutoLockChoices { get; }

    public IReadOnlyList<SettingChoice> ApprovalTimeoutChoices { get; }

    public IReadOnlyList<SettingChoice> RetentionChoices { get; }

    // ---- Message bar at the top of the screen ----

    [ObservableProperty]
    public partial bool HasStatus { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity StatusSeverity { get; set; } = InfoBarSeverity.Success;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    /// <summary>Technical text from the back end (English), shown small under the Portuguese message.</summary>
    [ObservableProperty]
    public partial string StatusDetail { get; set; } = "";

    public bool HasStatusDetail => StatusDetail.Length > 0;

    // ---- Servidor MCP ----

    /// <summary>Bound to the NumberBox, hence double. NaN when the box is empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPortValid), nameof(IsPortChanged), nameof(CanApplyPort))]
    public partial double PortValue { get; set; }

    [ObservableProperty]
    public partial bool StartServerWithApp { get; set; }

    /// <summary>Changed through <see cref="ChangeRequireClientTokenAsync"/>, because turning it off needs confirmation.</summary>
    [ObservableProperty]
    public partial bool RequireClientToken { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyPort), nameof(CanRestartServer))]
    public partial bool IsServerBusy { get; set; }

    [ObservableProperty]
    public partial bool ServerRunning { get; set; }

    /// <summary>"Em execução na porta 7410" or "Parado".</summary>
    [ObservableProperty]
    public partial string ServerStatusText { get; set; } = "";

    /// <summary>Technical reason from the server (English), shown small. Empty when there is none.</summary>
    [ObservableProperty]
    public partial string ServerDetail { get; set; } = "";

    public bool HasServerDetail => ServerDetail.Length > 0;

    public bool IsPortValid => !double.IsNaN(PortValue) && PortValue >= MinimumPort && PortValue <= MaximumPort;

    public bool IsPortChanged => IsPortValid && (int)Math.Round(PortValue) != _savedPort;

    public bool CanApplyPort => IsPortChanged && !IsServerBusy;

    public bool CanRestartServer => !IsServerBusy;

    // ---- Segurança ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLockNow), nameof(IsSecurityIdle))]
    public partial bool IsSecurityBusy { get; set; }

    public bool IsSecurityIdle => !IsSecurityBusy;

    /// <summary>Opposite of <see cref="IVault.UnlocksWithWindows"/>. Changed through <see cref="ChangeAskForMasterPasswordAsync"/>.</summary>
    public bool AskForMasterPassword => !_vault.UnlocksWithWindows;

    /// <summary>True when the master password is off, so a warning is shown.</summary>
    public bool ShowUnlockWarning => !AskForMasterPassword;

    public string MasterPasswordButtonText =>
        Loc.Get("Settings", _vault.HasMasterPassword ? "ChangeMasterPassword" : "CreateMasterPassword");

    public bool CanLockNow => !IsSecurityBusy && _vault.HasMasterPassword && !_vault.UnlocksWithWindows;

    [ObservableProperty]
    public partial int AutoLockMinutes { get; set; }

    [ObservableProperty]
    public partial bool LockWithWindows { get; set; }

    // ---- Aprovações ----

    [ObservableProperty]
    public partial int ApprovalTimeoutSeconds { get; set; }

    [ObservableProperty]
    public partial bool NotifyBlockedRequests { get; set; }

    // ---- Histórico ----

    [ObservableProperty]
    public partial int HistoryRetentionDays { get; set; }

    // ---- Aparência: 0 = Sistema, 1 = Claro, 2 = Escuro (order of the Segmented items) ----

    [ObservableProperty]
    public partial int ThemeIndex { get; set; }

    // ---- Inicialização ----

    /// <summary>Mirrors the "Doorman" value under HKCU\...\Run. Changing it writes the registry.</summary>
    [ObservableProperty]
    public partial bool StartWithWindows { get; set; }

    [ObservableProperty]
    public partial bool StartMinimized { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    // ---- Atualizações ----

    /// <summary>False on local builds and portable copies: the switch and the button are disabled.</summary>
    public bool UpdatesEligible => _updates.IsEligible;

    [ObservableProperty]
    public partial bool CheckForUpdates { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdates))]
    public partial bool IsCheckingUpdates { get; set; }

    [ObservableProperty]
    public partial string UpdateStatusText { get; set; } = "";

    public bool CanCheckUpdates => UpdatesEligible && !IsCheckingUpdates;

    // ---- Sobre ----

    public string VersionText
    {
        get
        {
            var version = typeof(SettingsViewModel).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            var plus = version.IndexOf('+');
            return plus >= 0 ? version[..plus] : version;
        }
    }

    public string DataDirectoryPath => AppServices.Current.DataDirectory;

    public string LogDirectoryPath => AppServices.Current.LogDirectory;

    // ---- Commands ----

    /// <summary>Saves the port and restarts the MCP server on it.</summary>
    [RelayCommand]
    private async Task ApplyPortAsync()
    {
        if (!CanApplyPort)
        {
            return;
        }

        var port = (int)Math.Round(PortValue);
        _savedPort = port;
        SaveSetting("Port", s => s with { Port = port });
        OnPropertyChanged(nameof(IsPortChanged));
        OnPropertyChanged(nameof(CanApplyPort));
        await RestartServerCoreAsync(Loc.Get("Settings", "PortApplied"));
    }

    [RelayCommand]
    private Task RestartServerAsync() => RestartServerCoreAsync(Loc.Get("Settings", "ServerRestarted"));

    /// <summary>Called when the "Exigir token" switch is pressed. Turning it off asks first.</summary>
    public async Task ChangeRequireClientTokenAsync(bool required)
    {
        if (_loading || required == RequireClientToken)
        {
            return;
        }

        if (!required)
        {
            var confirmed = Prompts is not null && await Prompts.ConfirmAsync(
                Loc.Get("Settings", "RequireTokenOffTitle"),
                Loc.Get("Settings", "RequireTokenOffText"),
                Loc.Get("Settings", "RequireTokenOffConfirm"));
            if (!confirmed)
            {
                // Puts the switch back: the binding reads the unchanged value again.
                OnPropertyChanged(nameof(RequireClientToken));
                return;
            }
        }

        RequireClientToken = required;
        SaveSetting(nameof(RequireClientToken), s => s with { RequireClientToken = required });
    }

    /// <summary>
    /// Called when the "Pedir a senha mestra ao abrir" switch is pressed. Off: asks for confirmation and wraps the key
    /// with Windows only. On: asks for a master password first when there is none, then removes the Windows wrap.
    /// Cancelling leaves the switch where it was.
    /// </summary>
    public async Task ChangeAskForMasterPasswordAsync(bool ask)
    {
        if (ask == AskForMasterPassword || IsSecurityBusy)
        {
            RefreshSecurity();
            return;
        }

        if (!ask)
        {
            var confirmed = Prompts is not null && await Prompts.ConfirmAsync(
                Loc.Get("Settings", "UnlockWithWindowsTitle"),
                Loc.Get("Settings", "UnlockWithWindowsText"),
                Loc.Get("Settings", "UnlockWithWindowsConfirm"));
            if (!confirmed)
            {
                RefreshSecurity();
                return;
            }

            if (await RunVaultAsync(() =>
                {
                    _vault.SetUnlockWithWindows(true);
                    return true;
                }))
            {
                _events.Add(AppEventType.WindowsUnlockEnabled);
                ShowSuccess(Loc.Get("Settings", "UnlockWithWindowsEnabled"));
            }

            return;
        }

        if (!_vault.HasMasterPassword)
        {
            var change = Prompts is null ? null : await Prompts.ChangeMasterPasswordAsync(
                false,
                Loc.Get("Settings", "CreateMasterPasswordTitle"),
                Loc.Get("Settings", "CreateMasterPasswordAction"));
            if (change is null)
            {
                RefreshSecurity();
                return;
            }

            if (!await RunVaultAsync(() =>
                {
                    _vault.SetMasterPassword(null, change.New);
                    return true;
                }))
            {
                return;
            }

            _events.Add(AppEventType.MasterPasswordChanged);
        }

        if (await RunVaultAsync(() =>
            {
                _vault.SetUnlockWithWindows(false);
                return true;
            }))
        {
            _events.Add(AppEventType.WindowsUnlockDisabled);
            ShowSuccess(Loc.Get("Settings", "UnlockWithWindowsDisabled"));
        }
    }

    /// <summary>"Criar senha mestra" or "Trocar senha mestra".</summary>
    [RelayCommand]
    private async Task ChangeMasterPasswordAsync()
    {
        if (Prompts is null || IsSecurityBusy)
        {
            return;
        }

        var hasPassword = _vault.HasMasterPassword;
        var change = await Prompts.ChangeMasterPasswordAsync(
            hasPassword,
            Loc.Get("Settings", hasPassword ? "ChangeMasterPasswordTitle" : "CreateMasterPasswordTitle"),
            Loc.Get("Settings", hasPassword ? "ChangeMasterPasswordAction" : "CreateMasterPasswordAction"));
        if (change is null)
        {
            return;
        }

        var changed = await RunVaultAsync(() => _vault.SetMasterPassword(change.Current, change.New));
        if (changed)
        {
            _events.Add(AppEventType.MasterPasswordChanged);
            ShowSuccess(Loc.Get("Settings", hasPassword ? "MasterPasswordChanged" : "MasterPasswordCreated"));
        }
        else
        {
            ShowError(Loc.Get("Settings", "CurrentPasswordWrong"), "");
        }

        RefreshSecurity();
    }

    /// <summary>"Procurar agora".</summary>
    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (!CanCheckUpdates)
        {
            return;
        }

        IsCheckingUpdates = true;
        UpdateStatusText = Loc.Get("Settings", "UpdateStatusChecking");
        try
        {
            var result = await _updates.CheckNowAsync();
            UpdateStatusText = result.Status switch
            {
                UpdateCheckStatus.Available => Loc.Format("Settings", "UpdateStatusAvailable", UpdateAssets.Format(result.Release!.Version)),
                UpdateCheckStatus.UpToDate => Loc.Get("Settings", "UpdateStatusUpToDate"),
                _ => Loc.Get("Settings", "UpdateStatusFailed"),
            };
        }
        catch (Exception)
        {
            UpdateStatusText = Loc.Get("Settings", "UpdateStatusFailed");
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    [RelayCommand]
    private void LockNow()
    {
        if (!CanLockNow)
        {
            return;
        }

        _vault.Lock();
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        if (Prompts is null)
        {
            return;
        }

        var confirmed = await Prompts.ConfirmAsync(
            Loc.Get("Settings", "ClearHistoryTitle"),
            Loc.Get("Settings", "ClearHistoryText"),
            Loc.Get("Settings", "ClearHistoryConfirm"));
        if (!confirmed)
        {
            return;
        }

        try
        {
            _history.Clear();
            _events.Add(AppEventType.HistoryCleared);
            ShowSuccess(Loc.Get("Settings", "HistoryClearedMessage"));
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("Settings", "ClearHistoryFailed"), ex.Message);
        }
    }

    [RelayCommand]
    private void OpenDataFolder() => OpenFolder(DataDirectoryPath);

    [RelayCommand]
    private void OpenLogFolder()
    {
        Directory.CreateDirectory(LogDirectoryPath);
        OpenFolder(LogDirectoryPath);
    }

    public void Dispose() => _server.StateChanged -= _serverChanged;

    // ---- Automatic saves (not while Load runs) ----

    partial void OnStartServerWithAppChanged(bool value) =>
        SaveSetting(nameof(StartServerWithApp), s => s with { StartServerWithApp = value });

    partial void OnAutoLockMinutesChanged(int value) =>
        SaveSetting(nameof(AutoLockMinutes), s => s with { AutoLockMinutes = value });

    partial void OnLockWithWindowsChanged(bool value) =>
        SaveSetting(nameof(LockWithWindows), s => s with { LockWithWindows = value });

    partial void OnApprovalTimeoutSecondsChanged(int value) =>
        SaveSetting(nameof(ApprovalTimeoutSeconds), s => s with { ApprovalTimeoutSeconds = value });

    partial void OnNotifyBlockedRequestsChanged(bool value) =>
        SaveSetting(nameof(NotifyBlockedRequests), s => s with { NotifyBlockedRequests = value });

    partial void OnHistoryRetentionDaysChanged(int value) =>
        SaveSetting(nameof(HistoryRetentionDays), s => s with { HistoryRetentionDays = value });

    partial void OnThemeIndexChanged(int value)
    {
        if (_loading)
        {
            return;
        }

        var theme = value switch
        {
            1 => AppTheme.Light,
            2 => AppTheme.Dark,
            _ => AppTheme.System,
        };
        SaveSetting(nameof(ThemeIndex), s => s with { Theme = theme });
        _theme.Apply(theme);
    }

    partial void OnCheckForUpdatesChanged(bool value) =>
        SaveSetting(nameof(CheckForUpdates), s => s with { CheckForUpdates = value });

    partial void OnStartMinimizedChanged(bool value) =>
        SaveSetting(nameof(StartMinimized), s => s with { StartMinimized = value });

    partial void OnCloseToTrayChanged(bool value) =>
        SaveSetting(nameof(CloseToTray), s => s with { CloseToTray = value });

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_loading)
        {
            return;
        }

        try
        {
            SetRunAtStartup(value);
        }
        catch (Exception ex)
        {
            // The registry refused: show the switch in its previous position, without saving.
            _loading = true;
            StartWithWindows = !value;
            _loading = false;
            ShowError(Loc.Get("Settings", "StartupFailed"), ex.Message);
            return;
        }

        SaveSetting(nameof(StartWithWindows), s => s with { StartWithWindows = value });
    }

    // ---- Helpers ----

    private void Load()
    {
        _loading = true;
        try
        {
            var settings = _settings.Load();
            _savedPort = settings.Port;
            PortValue = settings.Port;
            StartServerWithApp = settings.StartServerWithApp;
            RequireClientToken = settings.RequireClientToken;
            AutoLockMinutes = settings.AutoLockMinutes;
            LockWithWindows = settings.LockWithWindows;
            ApprovalTimeoutSeconds = settings.ApprovalTimeoutSeconds;
            NotifyBlockedRequests = settings.NotifyBlockedRequests;
            HistoryRetentionDays = settings.HistoryRetentionDays;
            ThemeIndex = settings.Theme switch
            {
                AppTheme.Light => 1,
                AppTheme.Dark => 2,
                _ => 0,
            };
            StartMinimized = settings.StartMinimized;
            CloseToTray = settings.CloseToTray;
            CheckForUpdates = settings.CheckForUpdates;

            // The registry is the truth for "Iniciar com o Windows": keep the saved flag in step with it.
            var registered = IsRunAtStartupRegistered();
            StartWithWindows = registered;
            if (settings.StartWithWindows != registered)
            {
                _settings.Save(settings with { StartWithWindows = registered });
            }
        }
        finally
        {
            _loading = false;
        }

        RefreshServer();
        RefreshSecurity();
        UpdateStatusText = InitialUpdateStatus();
    }

    private string InitialUpdateStatus() =>
        _updates.DisabledReason switch
        {
            UpdateDisabledReason.NoRepository => Loc.Get("Settings", "UpdateStatusNoRepository"),
            UpdateDisabledReason.NotInstalled => Loc.Get("Settings", "UpdateStatusNotInstalled"),
            _ => _updates.Available is { } release
                ? Loc.Format("Settings", "UpdateStatusAvailable", UpdateAssets.Format(release.Version))
                : Loc.Get("Settings", "UpdateStatusIdle"),
        };

    /// <summary>
    /// Saves one setting (load, change, save) and records it. Ignored while the screen is being filled and when
    /// the value did not actually change (controls such as Segmented re-raise their selection when loaded).
    /// </summary>
    private void SaveSetting(string name, Func<AppSettings, AppSettings> change)
    {
        if (_loading)
        {
            return;
        }

        var current = _settings.Load();
        var updated = change(current);
        if (updated == current)
        {
            return;
        }

        _settings.Save(updated);
        _events.Add(AppEventType.SettingsChanged, name);
    }

    private void RefreshServer()
    {
        ServerRunning = _server.IsRunning;
        ServerStatusText = ServerRunning
            ? Loc.Format("Settings", "ServerRunningOn", _server.Port ?? _savedPort)
            : string.IsNullOrWhiteSpace(_server.LastError)
                ? Loc.Get("Settings", "ServerStopped")
                : Loc.Format("Settings", "ServerFailedOn", _savedPort);

        ServerDetail = ServerRunning ? "" : _server.LastError ?? "";
        OnPropertyChanged(nameof(HasServerDetail));
    }

    private void RefreshSecurity()
    {
        OnPropertyChanged(nameof(AskForMasterPassword));
        OnPropertyChanged(nameof(ShowUnlockWarning));
        OnPropertyChanged(nameof(MasterPasswordButtonText));
        OnPropertyChanged(nameof(CanLockNow));
    }

    private async Task RestartServerCoreAsync(string successText)
    {
        IsServerBusy = true;
        try
        {
            await _server.StopAsync();
            await _server.StartAsync();
            if (_server.IsRunning)
            {
                ShowSuccess(successText);
            }
            else
            {
                ShowError(Loc.Get("Settings", "ServerRestartFailed"), _server.LastError ?? "");
            }
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("Settings", "ServerRestartFailed"), ex.Message);
        }
        finally
        {
            IsServerBusy = false;
            RefreshServer();
        }
    }

    /// <summary>Runs a vault operation on a worker thread (PBKDF2 takes about half a second). False when it failed.</summary>
    private async Task<bool> RunVaultAsync(Func<bool> operation)
    {
        IsSecurityBusy = true;
        try
        {
            return await Task.Run(operation);
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("Settings", "SecurityFailed"), ex.Message);
            return false;
        }
        finally
        {
            IsSecurityBusy = false;
            RefreshSecurity();
        }
    }

    private void ShowSuccess(string text)
    {
        StatusSeverity = InfoBarSeverity.Success;
        StatusText = text;
        StatusDetail = "";
        HasStatus = true;
        OnPropertyChanged(nameof(HasStatusDetail));
    }

    private void ShowError(string text, string technicalDetail)
    {
        StatusSeverity = InfoBarSeverity.Error;
        StatusText = text;
        StatusDetail = technicalDetail;
        HasStatus = true;
        OnPropertyChanged(nameof(HasStatusDetail));
    }

    private static string Minutes(int count) =>
        count == 1 ? Loc.Get("Settings", "MinuteOne") : Loc.Format("Settings", "MinutesCount", count);

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private static bool IsRunAtStartupRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(StartupValueName) is string;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Writes or removes the HKCU Run value: "&lt;Doorman.exe&gt;" --minimized.</summary>
    private static void SetRunAtStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (enabled)
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Doorman.exe");
            key.SetValue(StartupValueName, $"\"{exe}\" --minimized");
        }
        else
        {
            key.DeleteValue(StartupValueName, throwOnMissingValue: false);
        }
    }
}

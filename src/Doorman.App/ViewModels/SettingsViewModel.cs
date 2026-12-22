using System.Diagnostics;
using System.Reflection;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Storage;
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

    /// <summary>The password for a new backup file, typed twice (8 characters or more). Null when the person cancels.</summary>
    Task<string?> AskNewBackupPasswordAsync();

    /// <summary>The password of a backup file; <paramref name="error"/> is shown when the last one was wrong. Null on cancel.</summary>
    Task<string?> AskBackupFilePasswordAsync(string error);

    /// <summary>Asks for a typed confirmation before everything is replaced. True only when the person confirms.</summary>
    Task<bool> ConfirmReplaceAsync(int connections, int clients, int savedQueries);

    /// <summary>Save picker for a backup file. Null on cancel.</summary>
    Task<string?> PickBackupSavePathAsync(string suggestedName);

    /// <summary>Open picker for a backup file. Null on cancel.</summary>
    Task<string?> PickBackupOpenPathAsync();

    /// <summary>Folder picker. Null on cancel.</summary>
    Task<string?> PickFolderAsync();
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
    private readonly VaultLocker _locker;
    private readonly IMcpServer _server;
    private readonly IHistoryRepository _history;
    private readonly IEventLog _events;
    private readonly ThemeService _theme;
    private readonly UpdateService _updates;
    private readonly BackupManager _backups;
    private readonly IBackupService _backupFiles;
    private readonly AutoBackupService _autoBackup;
    private readonly TimeProvider _time;
    private readonly DispatcherQueue _dispatcher;
    private readonly EventHandler _serverChanged;
    private readonly EventHandler _autoBackupAttempted;
    private bool _loading;
    private int _savedPort;

    public SettingsViewModel(
        ISettingsStore settings,
        IVault vault,
        VaultLocker locker,
        IMcpServer server,
        IHistoryRepository history,
        IEventLog events,
        ThemeService theme,
        UpdateService updates,
        BackupManager backups,
        IBackupService backupFiles,
        AutoBackupService autoBackup,
        AssistantSettingsViewModel assistant,
        TimeProvider time)
    {
        _settings = settings;
        _vault = vault;
        _locker = locker;
        _server = server;
        _history = history;
        _events = events;
        _theme = theme;
        _updates = updates;
        _backups = backups;
        _backupFiles = backupFiles;
        _autoBackup = autoBackup;
        Assistant = assistant;
        _time = time;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _serverChanged = (_, _) => _dispatcher.TryEnqueue(RefreshServer);
        _server.StateChanged += _serverChanged;
        _autoBackupAttempted = (_, _) => _dispatcher.TryEnqueue(RefreshAutoBackup);
        _autoBackup.Attempted += _autoBackupAttempted;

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

        var console = _settings.Load();
        ConsoleMaxRowsChoices = new[] { 100, 500, 1000, 5000, 10000 }.Append(console.ConsoleMaxRows)
            .Where(value => value > 0).Distinct().Order()
            .Select(value => new SettingChoice(value, Loc.Format("Settings", "ConsoleRowsCount", value.ToString("N0", Formatting.Culture))))
            .ToArray();
        ConsoleTimeoutChoices = new[] { 30, 60, 120, 300, 600 }.Append(console.ConsoleTimeoutSeconds)
            .Where(value => value > 0).Distinct().Order()
            .Select(value => new SettingChoice(value, value % 60 == 0 ? Minutes(value / 60) : Loc.Format("Settings", "SecondsCount", value)))
            .ToArray();

        var keep = _settings.Load().AutoBackupKeep;
        var keepValues = new[] { 3, 7, 14, 30 }.Append(keep).Where(value => value > 0).Distinct().Order();
        AutoBackupKeepChoices = keepValues.Select(value => new SettingChoice(value, Loc.Format("Settings", "BackupCopies", value))).ToArray();

        Load();
    }

    /// <summary>Dialog host, set by the page right after it is created.</summary>
    public ISettingsPrompts? Prompts { get; set; }

    /// <summary>The "Assistente" section.</summary>
    public AssistantSettingsViewModel Assistant { get; }

    public IReadOnlyList<SettingChoice> AutoLockChoices { get; }

    public IReadOnlyList<SettingChoice> ApprovalTimeoutChoices { get; }

    public IReadOnlyList<SettingChoice> RetentionChoices { get; }

    public IReadOnlyList<SettingChoice> AutoBackupKeepChoices { get; }

    public IReadOnlyList<SettingChoice> ConsoleMaxRowsChoices { get; }

    public IReadOnlyList<SettingChoice> ConsoleTimeoutChoices { get; }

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

    // ---- Console ----

    [ObservableProperty]
    public partial int ConsoleMaxRows { get; set; }

    [ObservableProperty]
    public partial int ConsoleTimeoutSeconds { get; set; }

    // ---- Histórico ----

    [ObservableProperty]
    public partial int HistoryRetentionDays { get; set; }

    // ---- Backup ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackupIdle))]
    public partial bool IsBackupBusy { get; set; }

    public bool IsBackupIdle => !IsBackupBusy;

    /// <summary>Changed through <see cref="ChangeAutoBackupEnabledAsync"/>, because turning it on may need a folder.</summary>
    [ObservableProperty]
    public partial bool AutoBackupEnabled { get; set; }

    [ObservableProperty]
    public partial int AutoBackupKeep { get; set; }

    /// <summary>The chosen folder, or "Nenhuma pasta escolhida".</summary>
    [ObservableProperty]
    public partial string AutoBackupFolderText { get; set; } = "";

    /// <summary>"Último backup: ..." or "Nenhum backup automático feito ainda".</summary>
    [ObservableProperty]
    public partial string AutoBackupStatusText { get; set; } = "";

    /// <summary>Technical reason (English) of the last failed automatic backup. Empty when the last one worked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAutoBackupError))]
    public partial string AutoBackupError { get; set; } = "";

    public bool HasAutoBackupError => AutoBackupError.Length > 0;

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

    /// <summary>"Fazer backup completo": file password, then where to save it.</summary>
    [RelayCommand]
    private async Task CreateBackupAsync()
    {
        if (Prompts is null || IsBackupBusy || _vault.State != VaultState.Unlocked)
        {
            return;
        }

        var password = await Prompts.AskNewBackupPasswordAsync();
        if (password is null)
        {
            return;
        }

        var path = await Prompts.PickBackupSavePathAsync($"doorman-backup-{_time.GetLocalNow():yyyyMMdd}");
        if (path is null)
        {
            return;
        }

        IsBackupBusy = true;
        try
        {
            // Reading the vault and PBKDF2 take a moment: keep them off the UI thread.
            var content = await Task.Run(() => _backupFiles.Create(_backups.Collect(_time.GetUtcNow()), password));
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _events.Add(AppEventType.BackupExported, Loc.Format("Settings", "BackupEventSubject", Path.GetFileName(path)));
            ShowSuccess(Loc.Get("Settings", "BackupCreated"));
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("Settings", "BackupCreateFailed"), ex.Message);
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    /// <summary>
    /// "Substituir tudo por um backup": file, its password (asked again after each wrong one), a typed confirmation, then
    /// the replacement. Nothing is changed before the confirmation.
    /// </summary>
    [RelayCommand]
    private async Task RestoreBackupAsync()
    {
        if (Prompts is null || IsBackupBusy || _vault.State != VaultState.Unlocked)
        {
            return;
        }

        var path = await Prompts.PickBackupOpenPathAsync();
        if (path is null)
        {
            return;
        }

        IsBackupBusy = true;
        try
        {
            var content = await File.ReadAllTextAsync(path);
            var backup = await ReadBackupAsync(content);
            if (backup is null)
            {
                return;
            }

            if (!await Prompts.ConfirmReplaceAsync(backup.Connections.Count, backup.Clients.Count, backup.SavedQueries.Count))
            {
                return;
            }

            await Task.Run(() => _backups.Restore(backup));
            _events.Add(AppEventType.BackupImported, Loc.Format("Settings", "BackupEventSubject", Path.GetFileName(path)));

            // The restored settings are now the saved ones: show them, apply the theme and restart the server on them.
            Load();
            Assistant.Load();
            _theme.Apply(_settings.Load().Theme);
            await RestoreServerAsync();
            ShowSuccess(Loc.Get("Settings", "BackupRestored"));
        }
        catch (InvalidDataException ex)
        {
            ShowError(Loc.Get("Settings", "BackupInvalid"), ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(Loc.Get("Settings", "BackupRestoreFailed"), ex.Message);
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    /// <summary>Asks for the file password until it is right. Null when the person cancels.</summary>
    private async Task<FullBackup?> ReadBackupAsync(string content)
    {
        var error = "";
        while (true)
        {
            var password = await Prompts!.AskBackupFilePasswordAsync(error);
            if (password is null)
            {
                return null;
            }

            try
            {
                return await Task.Run(() => _backupFiles.Read(content, password));
            }
            catch (PackagePasswordException)
            {
                error = Loc.Get("Settings", "BackupPasswordWrong");
            }
        }
    }

    private async Task RestoreServerAsync()
    {
        try
        {
            await _server.StopAsync();
            if (_settings.Load().StartServerWithApp)
            {
                await _server.StartAsync();
            }
        }
        catch (Exception)
        {
            // The server state shown on the screen tells the story; the restore itself already succeeded.
        }
        finally
        {
            RefreshServer();
        }
    }

    /// <summary>Called when the "Backup automático" switch is pressed. Turning it on asks for a folder first, when none was chosen.</summary>
    public async Task ChangeAutoBackupEnabledAsync(bool enabled)
    {
        if (_loading || enabled == AutoBackupEnabled)
        {
            return;
        }

        if (enabled && string.IsNullOrWhiteSpace(_settings.Load().AutoBackupFolder))
        {
            var folder = Prompts is null ? null : await Prompts.PickFolderAsync();
            if (folder is null)
            {
                // Puts the switch back: the binding reads the unchanged value again.
                OnPropertyChanged(nameof(AutoBackupEnabled));
                return;
            }

            SaveSetting("AutoBackupFolder", s => s with { AutoBackupFolder = folder });
        }

        AutoBackupEnabled = enabled;
        SaveSetting(nameof(AutoBackupEnabled), s => s with { AutoBackupEnabled = enabled });
        RefreshAutoBackup();
        if (enabled)
        {
            await RunAutoBackupIfDueAsync();
        }
    }

    [RelayCommand]
    private async Task ChooseAutoBackupFolderAsync()
    {
        var folder = Prompts is null ? null : await Prompts.PickFolderAsync();
        if (folder is null)
        {
            return;
        }

        SaveSetting("AutoBackupFolder", s => s with { AutoBackupFolder = folder });
        RefreshAutoBackup();
        if (AutoBackupEnabled)
        {
            await RunAutoBackupIfDueAsync();
        }
    }

    private async Task RunAutoBackupIfDueAsync()
    {
        await Task.Run(_autoBackup.RunIfDue);
        RefreshAutoBackup();
    }

    [RelayCommand]
    private void LockNow()
    {
        if (!CanLockNow)
        {
            return;
        }

        _ = _locker.LockAsync(automatic: false);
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

    public void Dispose()
    {
        _server.StateChanged -= _serverChanged;
        _autoBackup.Attempted -= _autoBackupAttempted;
        Assistant.Dispose();
    }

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

    partial void OnConsoleMaxRowsChanged(int value) =>
        SaveSetting(nameof(ConsoleMaxRows), s => s with { ConsoleMaxRows = value });

    partial void OnConsoleTimeoutSecondsChanged(int value) =>
        SaveSetting(nameof(ConsoleTimeoutSeconds), s => s with { ConsoleTimeoutSeconds = value });

    partial void OnHistoryRetentionDaysChanged(int value) =>
        SaveSetting(nameof(HistoryRetentionDays), s => s with { HistoryRetentionDays = value });

    partial void OnAutoBackupKeepChanged(int value) =>
        SaveSetting(nameof(AutoBackupKeep), s => s with { AutoBackupKeep = value });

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
            ConsoleMaxRows = settings.ConsoleMaxRows;
            ConsoleTimeoutSeconds = settings.ConsoleTimeoutSeconds;
            ThemeIndex = settings.Theme switch
            {
                AppTheme.Light => 1,
                AppTheme.Dark => 2,
                _ => 0,
            };
            StartMinimized = settings.StartMinimized;
            CloseToTray = settings.CloseToTray;
            CheckForUpdates = settings.CheckForUpdates;
            AutoBackupEnabled = settings.AutoBackupEnabled;
            AutoBackupKeep = settings.AutoBackupKeep;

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
        RefreshAutoBackup();
        UpdateStatusText = InitialUpdateStatus();
    }

    private void RefreshAutoBackup()
    {
        var settings = _settings.Load();
        AutoBackupFolderText = string.IsNullOrWhiteSpace(settings.AutoBackupFolder)
            ? Loc.Get("Settings", "AutoBackupNoFolder")
            : settings.AutoBackupFolder;
        AutoBackupStatusText = settings.LastAutoBackupAt is { } last
            ? Loc.Format("Settings", "AutoBackupLast", Formatting.ShortDateTime(last))
            : Loc.Get("Settings", "AutoBackupNever");
        AutoBackupError = _autoBackup.LastError ?? "";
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

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Storage;

namespace Doorman.App.ViewModels;

public enum SetupStep
{
    Welcome,

    /// <summary>New vault or restore from a backup.</summary>
    Origin,
    Protection,
    Password,
    Server,

    /// <summary>Restoring only: backup file and its password. Takes the place of <see cref="Server"/>.</summary>
    Backup,
}

/// <summary>
/// First-run wizard: welcome, new vault or restore, protection choice, master password (optional), then either the MCP
/// port and start-up (new vault) or the backup file (restore).
/// </summary>
public sealed partial class SetupViewModel : ObservableObject
{
    public const int MinimumPasswordLength = 8;
    public const int MinimumPort = 1024;
    public const int MaximumPort = 65535;
    public const int DefaultPort = 7410;

    private readonly IVault _vault;
    private readonly ISettingsStore _settings;
    private readonly IMcpServer _server;
    private readonly BackupManager _backups;
    private readonly IBackupService _backupFiles;
    private readonly ThemeService _theme;

    public SetupViewModel(
        IVault vault,
        ISettingsStore settings,
        IMcpServer server,
        BackupManager backups,
        IBackupService backupFiles,
        ThemeService theme)
    {
        _vault = vault;
        _settings = settings;
        _server = server;
        _backups = backups;
        _backupFiles = backupFiles;
        _theme = theme;
        Port = DefaultPort;
        RefreshState();
    }

    [ObservableProperty]
    public partial SetupStep CurrentStep { get; set; } = SetupStep.Welcome;

    /// <summary>True = "Senha mestra (recomendado)"; false = "Sem senha mestra".</summary>
    [ObservableProperty]
    public partial bool UseMasterPassword { get; set; } = true;

    /// <summary>True = "Restaurar de um backup"; false = "Criar cofre novo".</summary>
    [ObservableProperty]
    public partial bool RestoreFromBackup { get; set; }

    [ObservableProperty]
    public partial string BackupPath { get; set; } = "";

    [ObservableProperty]
    public partial string BackupFilePassword { get; set; } = "";

    /// <summary>
    /// Set by the page: asks for the typed confirmation (connections, clients, saved queries in the backup) when the
    /// database still holds data. Without it, restoring over existing data is refused.
    /// </summary>
    public Func<int, int, int, Task<bool>>? ConfirmReplaceAsync { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string PasswordConfirmation { get; set; } = "";

    /// <summary>Bound to a NumberBox, hence double. Rounded to an int when saved.</summary>
    [ObservableProperty]
    public partial double Port { get; set; }

    [ObservableProperty]
    public partial bool StartServerWithApp { get; set; } = true;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = "";

    public bool IsWelcomeStep => CurrentStep == SetupStep.Welcome;

    public bool IsOriginStep => CurrentStep == SetupStep.Origin;

    public bool IsBackupStep => CurrentStep == SetupStep.Backup;

    public bool HasBackupPath => BackupPath.Length > 0;

    public bool IsProtectionStep => CurrentStep == SetupStep.Protection;

    public bool IsPasswordStep => CurrentStep == SetupStep.Password;

    public bool IsServerStep => CurrentStep == SetupStep.Server;

    public bool ShowNoPasswordWarning => !UseMasterPassword;

    public bool ShowNextButton => !IsServerStep && !IsBackupStep;

    public bool ShowFinishButton => IsServerStep;

    public bool ShowRestoreButton => IsBackupStep;

    public int TotalSteps => UseMasterPassword ? 5 : 4;

    public int StepNumber => CurrentStep switch
    {
        SetupStep.Welcome => 1,
        SetupStep.Origin => 2,
        SetupStep.Protection => 3,
        SetupStep.Password => 4,
        _ => UseMasterPassword ? 5 : 4,
    };

    public string StepCounterText => Loc.Format("Setup", "StepCounter", StepNumber, TotalSteps);

    public double StepProgress => StepNumber * 100.0 / TotalSteps;

    /// <summary>Validation message for the password step; empty when there is nothing to report.</summary>
    public string PasswordError
    {
        get
        {
            if (Password.Length > 0 && Password.Length < MinimumPasswordLength)
            {
                return Loc.Get("Setup", "PasswordTooShort");
            }

            if (PasswordConfirmation.Length > 0 && PasswordConfirmation != Password)
            {
                return Loc.Get("Setup", "PasswordMismatch");
            }

            return "";
        }
    }

    public bool HasPasswordError => PasswordError.Length > 0;

    public bool IsPasswordValid => Password.Length >= MinimumPasswordLength && Password == PasswordConfirmation;

    public double StrengthValue => PasswordStrength.Level(Password) * 25.0;

    public string StrengthSummary => Loc.Format("Setup", "StrengthFormat", Loc.Get("Setup", "Strength" + PasswordStrength.Level(Password)));

    public bool IsPortValid => Port >= MinimumPort && Port <= MaximumPort;

    public bool HasError => ErrorMessage.Length > 0;

    public bool IsNextEnabled => !IsBusy && CurrentStep switch
    {
        SetupStep.Password => IsPasswordValid,
        SetupStep.Server => false,
        SetupStep.Backup => false,
        _ => true,
    };

    public bool IsBackEnabled => !IsBusy && CurrentStep != SetupStep.Welcome;

    public bool IsFinishEnabled => !IsBusy && IsServerStep && IsPortValid;

    public bool IsRestoreEnabled => !IsBusy && IsBackupStep && BackupPath.Length > 0 && BackupFilePassword.Length > 0;

    private SetupStep LastStep => RestoreFromBackup ? SetupStep.Backup : SetupStep.Server;

    [RelayCommand]
    private void Next()
    {
        CurrentStep = CurrentStep switch
        {
            SetupStep.Welcome => SetupStep.Origin,
            SetupStep.Origin => SetupStep.Protection,
            SetupStep.Protection => UseMasterPassword ? SetupStep.Password : LastStep,
            SetupStep.Password => LastStep,
            _ => CurrentStep,
        };
    }

    [RelayCommand]
    private void Back()
    {
        CurrentStep = CurrentStep switch
        {
            SetupStep.Origin => SetupStep.Welcome,
            SetupStep.Protection => SetupStep.Origin,
            SetupStep.Password => SetupStep.Protection,
            SetupStep.Server or SetupStep.Backup => UseMasterPassword ? SetupStep.Password : SetupStep.Protection,
            _ => CurrentStep,
        };
    }

    /// <summary>
    /// Restores into the new vault: reads the file first (so a wrong password or a bad file changes nothing), asks to
    /// confirm when the database still holds data, creates the vault, restores and starts the server as the backup's
    /// settings say. Connections come back disabled.
    /// </summary>
    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (!IsRestoreEnabled)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = "";
        try
        {
            var path = BackupPath;
            var filePassword = BackupFilePassword;
            var content = await File.ReadAllTextAsync(path);

            // PBKDF2 takes about half a second: keep it off the UI thread.
            var backup = await Task.Run(() => _backupFiles.Read(content, filePassword));

            if (await Task.Run(_backups.HasData))
            {
                var confirmed = ConfirmReplaceAsync is not null && await ConfirmReplaceAsync(
                    backup.Connections.Count, backup.Clients.Count, backup.SavedQueries.Count);
                if (!confirmed)
                {
                    return;
                }
            }

            var masterPassword = UseMasterPassword ? Password : null;
            App.Current.StartPage = "Connections";
            await Task.Run(() =>
            {
                _vault.Initialize(masterPassword);
                _backups.Restore(backup);
            });

            var settings = _settings.Load();
            _theme.Apply(settings.Theme);
            await _server.StopAsync();
            if (settings.StartServerWithApp)
            {
                await _server.StartAsync();
            }
        }
        catch (PackagePasswordException)
        {
            ErrorMessage = Loc.Get("Setup", "BackupPasswordWrong");
        }
        catch (InvalidDataException ex)
        {
            ErrorMessage = Loc.Format("Setup", "BackupInvalid", ex.Message);
        }
        catch (Exception ex)
        {
            ErrorMessage = Loc.Format("Setup", "RestoreFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Saves the settings, creates the vault on a background thread and starts (or restarts) the MCP server.</summary>
    [RelayCommand]
    private async Task FinishAsync()
    {
        if (!IsFinishEnabled)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = "";
        try
        {
            var newPort = (int)Math.Round(Port);
            var current = _settings.Load();
            var portChanged = newPort != current.Port;
            var startServer = StartServerWithApp;
            var password = UseMasterPassword ? Password : null;

            _settings.Save(current with { Port = newPort, StartServerWithApp = startServer });

            // The shell opens on Connections after the first run (consumed once by ShellPage).
            App.Current.StartPage = "Connections";

            // PBKDF2 takes about half a second: keep it off the UI thread.
            await Task.Run(() => _vault.Initialize(password));

            if (startServer)
            {
                if (portChanged || !_server.IsRunning)
                {
                    await _server.StopAsync();
                    await _server.StartAsync();
                }
            }
            else
            {
                await _server.StopAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = Loc.Format("Setup", "InitializeFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnCurrentStepChanged(SetupStep value) => RefreshState();

    partial void OnUseMasterPasswordChanged(bool value) => RefreshState();

    partial void OnPasswordChanged(string value) => RefreshState();

    partial void OnPasswordConfirmationChanged(string value) => RefreshState();

    partial void OnRestoreFromBackupChanged(bool value) => RefreshState();

    partial void OnBackupPathChanged(string value) => RefreshState();

    partial void OnBackupFilePasswordChanged(string value) => RefreshState();

    partial void OnPortChanged(double value) => RefreshState();

    partial void OnStartServerWithAppChanged(bool value) => RefreshState();

    partial void OnIsBusyChanged(bool value) => RefreshState();

    partial void OnErrorMessageChanged(string value) => RefreshState();

    /// <summary>Raises change notifications for every computed property, so the bindings stay in step with the inputs.</summary>
    private void RefreshState()
    {
        OnPropertyChanged(nameof(IsWelcomeStep));
        OnPropertyChanged(nameof(IsOriginStep));
        OnPropertyChanged(nameof(IsBackupStep));
        OnPropertyChanged(nameof(HasBackupPath));
        OnPropertyChanged(nameof(ShowRestoreButton));
        OnPropertyChanged(nameof(IsRestoreEnabled));
        OnPropertyChanged(nameof(IsProtectionStep));
        OnPropertyChanged(nameof(IsPasswordStep));
        OnPropertyChanged(nameof(IsServerStep));
        OnPropertyChanged(nameof(ShowNoPasswordWarning));
        OnPropertyChanged(nameof(ShowNextButton));
        OnPropertyChanged(nameof(ShowFinishButton));
        OnPropertyChanged(nameof(TotalSteps));
        OnPropertyChanged(nameof(StepNumber));
        OnPropertyChanged(nameof(StepCounterText));
        OnPropertyChanged(nameof(StepProgress));
        OnPropertyChanged(nameof(PasswordError));
        OnPropertyChanged(nameof(HasPasswordError));
        OnPropertyChanged(nameof(IsPasswordValid));
        OnPropertyChanged(nameof(StrengthValue));
        OnPropertyChanged(nameof(StrengthSummary));
        OnPropertyChanged(nameof(IsPortValid));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(IsNextEnabled));
        OnPropertyChanged(nameof(IsBackEnabled));
        OnPropertyChanged(nameof(IsFinishEnabled));
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

public enum SetupStep
{
    Welcome,
    Protection,
    Password,
    Server,
}

/// <summary>First-run wizard: welcome, protection choice, master password (optional), MCP port and start-up.</summary>
public sealed partial class SetupViewModel : ObservableObject
{
    public const int MinimumPasswordLength = 8;
    public const int MinimumPort = 1024;
    public const int MaximumPort = 65535;
    public const int DefaultPort = 7410;

    private readonly IVault _vault;
    private readonly ISettingsStore _settings;
    private readonly IMcpServer _server;

    public SetupViewModel(IVault vault, ISettingsStore settings, IMcpServer server)
    {
        _vault = vault;
        _settings = settings;
        _server = server;
        Port = DefaultPort;
        RefreshState();
    }

    [ObservableProperty]
    public partial SetupStep CurrentStep { get; set; } = SetupStep.Welcome;

    /// <summary>True = "Senha mestra (recomendado)"; false = "Sem senha mestra".</summary>
    [ObservableProperty]
    public partial bool UseMasterPassword { get; set; } = true;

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

    public bool IsProtectionStep => CurrentStep == SetupStep.Protection;

    public bool IsPasswordStep => CurrentStep == SetupStep.Password;

    public bool IsServerStep => CurrentStep == SetupStep.Server;

    public bool ShowNoPasswordWarning => !UseMasterPassword;

    public bool ShowNextButton => !IsServerStep;

    public bool ShowFinishButton => IsServerStep;

    public int TotalSteps => UseMasterPassword ? 4 : 3;

    public int StepNumber => CurrentStep switch
    {
        SetupStep.Welcome => 1,
        SetupStep.Protection => 2,
        SetupStep.Password => 3,
        _ => UseMasterPassword ? 4 : 3,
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
        _ => true,
    };

    public bool IsBackEnabled => !IsBusy && CurrentStep != SetupStep.Welcome;

    public bool IsFinishEnabled => !IsBusy && IsServerStep && IsPortValid;

    [RelayCommand]
    private void Next()
    {
        CurrentStep = CurrentStep switch
        {
            SetupStep.Welcome => SetupStep.Protection,
            SetupStep.Protection => UseMasterPassword ? SetupStep.Password : SetupStep.Server,
            SetupStep.Password => SetupStep.Server,
            _ => CurrentStep,
        };
    }

    [RelayCommand]
    private void Back()
    {
        CurrentStep = CurrentStep switch
        {
            SetupStep.Protection => SetupStep.Welcome,
            SetupStep.Password => SetupStep.Protection,
            SetupStep.Server => UseMasterPassword ? SetupStep.Password : SetupStep.Protection,
            _ => CurrentStep,
        };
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

    partial void OnPortChanged(double value) => RefreshState();

    partial void OnStartServerWithAppChanged(bool value) => RefreshState();

    partial void OnIsBusyChanged(bool value) => RefreshState();

    partial void OnErrorMessageChanged(string value) => RefreshState();

    /// <summary>Raises change notifications for every computed property, so the bindings stay in step with the inputs.</summary>
    private void RefreshState()
    {
        OnPropertyChanged(nameof(IsWelcomeStep));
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

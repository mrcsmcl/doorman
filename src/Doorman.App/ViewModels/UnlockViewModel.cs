using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>Unlock screen and the "forgot the master password" erase.</summary>
public sealed partial class UnlockViewModel : ObservableObject
{
    private readonly IVault _vault;
    private readonly IEventLog _events;
    private readonly IConnectionRepository _connections;
    private readonly IHistoryRepository _history;
    private readonly IAssistantStore _assistant;

    public UnlockViewModel(
        IVault vault, IEventLog events, IConnectionRepository connections, IHistoryRepository history, IAssistantStore assistant)
    {
        _vault = vault;
        _events = events;
        _connections = connections;
        _history = history;
        _assistant = assistant;
    }

    /// <summary>True when the vault opens with Windows (no master password): the screen shows one button instead.</summary>
    public bool UnlocksWithWindows => _vault.UnlocksWithWindows;

    [ObservableProperty]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = "";

    /// <summary>Text typed in the erase dialog; the erase is allowed only when it equals the EraseKeyword resource.</summary>
    [ObservableProperty]
    public partial string EraseConfirmation { get; set; } = "";

    public bool HasError => ErrorMessage.Length > 0;

    public bool CanUnlock => !IsBusy && Password.Length > 0;

    public bool CanUnlockWithWindows => !IsBusy;

    public bool CanConfirmErase =>
        string.Equals(EraseConfirmation, Loc.Get("Unlock", "EraseKeyword"), StringComparison.Ordinal);

    partial void OnPasswordChanged(string value) => OnPropertyChanged(nameof(CanUnlock));

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUnlock));
        OnPropertyChanged(nameof(CanUnlockWithWindows));
    }

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    partial void OnEraseConfirmationChanged(string value) => OnPropertyChanged(nameof(CanConfirmErase));

    [RelayCommand]
    private async Task UnlockAsync()
    {
        if (!CanUnlock)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = "";
        var password = Password;
        try
        {
            // PBKDF2 takes about half a second: keep it off the UI thread.
            var unlocked = await Task.Run(() => _vault.TryUnlock(password));
            if (unlocked)
            {
                Password = "";
            }
            else
            {
                ErrorMessage = Loc.Get("Unlock", "WrongPassword");
                _events.Add(AppEventType.VaultUnlockFailed);
            }
        }
        catch (CryptographicException)
        {
            ErrorMessage = Loc.Get("Unlock", "UnlockFailed");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnlockWithWindowsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = "";
        try
        {
            var unlocked = await Task.Run(() => _vault.TryUnlockWithWindows());
            if (!unlocked)
            {
                ErrorMessage = Loc.Get("Unlock", "WindowsUnlockFailed");
            }
        }
        catch (CryptographicException)
        {
            ErrorMessage = Loc.Get("Unlock", "WindowsUnlockFailed");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Erases saved connection passwords, the assistant key, the encrypted history SQL and the vault itself. Requires the typed confirmation.</summary>
    [RelayCommand]
    private void Erase()
    {
        if (!CanConfirmErase)
        {
            return;
        }

        try
        {
            _connections.ClearEncryptedPasswords();
            _history.ClearEncryptedContent();
            _assistant.SaveEncryptedKey(null);
            _vault.Erase();
            EraseConfirmation = "";
            ErrorMessage = "";
        }
        catch (Exception ex)
        {
            ErrorMessage = Loc.Format("Unlock", "EraseFailed", ex.Message);
        }
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;

namespace Doorman.App.ViewModels;

/// <summary>Form state of the "criar" or "trocar senha mestra" dialog: optional current password, new password and its confirmation.</summary>
public sealed partial class MasterPasswordDialogViewModel : ObservableObject
{
    public MasterPasswordDialogViewModel(bool requireCurrent) => RequireCurrent = requireCurrent;

    /// <summary>True when the vault already has a master password, so the current one must be typed.</summary>
    public bool RequireCurrent { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm))]
    public partial string Current { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StrengthValue), nameof(StrengthText), nameof(ErrorText), nameof(CanConfirm))]
    public partial string New { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorText), nameof(CanConfirm))]
    public partial string Confirmation { get; set; } = "";

    public double StrengthValue => PasswordStrength.Level(New) * 25.0;

    public string StrengthText => Loc.Format("Setup", "StrengthFormat", Loc.Get("Setup", "Strength" + PasswordStrength.Level(New)));

    /// <summary>Validation message for the new password; empty when there is nothing to report.</summary>
    public string ErrorText
    {
        get
        {
            if (New.Length > 0 && New.Length < SettingsViewModel.MinimumPasswordLength)
            {
                return Loc.Get("Setup", "PasswordTooShort");
            }

            if (Confirmation.Length > 0 && Confirmation != New)
            {
                return Loc.Get("Setup", "PasswordMismatch");
            }

            return "";
        }
    }

    public bool CanConfirm =>
        (!RequireCurrent || Current.Length > 0)
        && New.Length >= SettingsViewModel.MinimumPasswordLength
        && New == Confirmation;

    /// <summary>The values after the dialog is confirmed. The current password is only set when it is required.</summary>
    public MasterPasswordChange ToChange() => new(RequireCurrent ? Current : null, New);
}

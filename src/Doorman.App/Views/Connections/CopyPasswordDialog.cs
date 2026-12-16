using Doorman.App.Services;
using Doorman.Security;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>
/// "Copiar senha" on a vault with a master password: asks for it again and checks it (off the UI thread) before
/// closing; a wrong one keeps the dialog open. Built in code because it is only a text and a box.
/// </summary>
internal sealed class CopyPasswordDialog : ContentDialog
{
    private readonly PlaintextAccessGuard _guard;
    private readonly PasswordBox _input;
    private readonly InfoBar _error;

    /// <param name="guard">Checks the master password.</param>
    /// <param name="title">"Copiar senha" or "Copiar senha de gravação".</param>
    /// <param name="text">What is copied and for how long.</param>
    public CopyPasswordDialog(PlaintextAccessGuard guard, string title, string text)
    {
        _guard = guard;
        Title = title;
        PrimaryButtonText = Loc.Get("Connections", "CopyPasswordAction");
        CloseButtonText = Loc.Get("Connections", "CancelButton");
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;

        _input = new PasswordBox { Header = Loc.Get("Connections", "CopyPasswordMasterHeader"), MaxLength = 256 };
        _input.PasswordChanged += (_, _) => IsPrimaryButtonEnabled = _input.Password.Length > 0;
        _error = new InfoBar
        {
            Severity = InfoBarSeverity.Error,
            IsClosable = false,
            IsOpen = false,
            Message = Loc.Get("Connections", "MasterPasswordWrong"),
        };

        var panel = new StackPanel { Width = 420, Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(_input);
        panel.Children.Add(_error);
        Content = panel;
        PrimaryButtonClick += OnPrimaryButtonClick;

        // Forget the typed master password once the dialog is gone (not during the click: that would disable the button).
        Closed += (_, _) => _input.Password = "";
    }

    /// <summary>Set after <see cref="ContentDialogResult.Primary"/>: the master password was right.</summary>
    public PlaintextGrant? Grant { get; private set; }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var typed = _input.Password;
            Grant = await Task.Run(() => _guard.WithMasterPassword(typed));
            if (Grant is null)
            {
                args.Cancel = true;
                _input.Password = "";
                _error.IsOpen = true;
            }
        }
        finally
        {
            deferral.Complete();
        }
    }
}

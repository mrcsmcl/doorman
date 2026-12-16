using Doorman.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>
/// Last question before a backup replaces everything: says what will be lost and enables the button only when the
/// confirmation word is typed exactly. Built in code because it is only a text and a box.
/// </summary>
internal sealed class ReplaceBackupDialog : ContentDialog
{
    private readonly string _word = Loc.Get("Settings", "ReplaceBackupWord");

    public ReplaceBackupDialog(int connections, int clients, int savedQueries)
    {
        Title = Loc.Get("Settings", "ReplaceBackupTitle");
        PrimaryButtonText = Loc.Get("Settings", "ReplaceBackupConfirm");
        CloseButtonText = Loc.Get("Connections", "CancelButton");
        DefaultButton = ContentDialogButton.Close;
        IsPrimaryButtonEnabled = false;

        var input = new TextBox
        {
            Header = Loc.Format("Settings", "ReplaceBackupInputHeader", _word),
            MaxLength = 32,
        };
        input.TextChanged += (_, _) => IsPrimaryButtonEnabled = string.Equals(input.Text.Trim(), _word, StringComparison.Ordinal);

        var panel = new StackPanel { Width = 440, Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Format("Settings", "ReplaceBackupText", connections, clients, savedQueries),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(input);
        Content = panel;
    }
}

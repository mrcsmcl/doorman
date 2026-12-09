using Doorman.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views.Shared;

/// <summary>Yes/no confirmation shown before a destructive or hard-to-undo action.</summary>
internal static class ConfirmDialogs
{
    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string text, string confirmText)
    {
        var dialog = new ContentDialog
        {
            Style = DialogExtensions.DialogStyle,
            XamlRoot = root,
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = confirmText,
            CloseButtonText = Loc.Get("Connections", "CancelButton"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowThemedAsync() == ContentDialogResult.Primary;
    }
}

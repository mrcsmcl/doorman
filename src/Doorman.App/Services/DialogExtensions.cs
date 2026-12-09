using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App;

/// <summary>
/// Every dialog is shown through <see cref="ShowThemedAsync"/>. A ContentDialog lives in a popup layer, so in
/// WinUI 3 it neither inherits the theme chosen in Configurações (it follows the Windows theme instead) nor, when
/// created in code or subclassed, the Windows 11 style with rounded corners and spaced buttons.
/// </summary>
internal static class DialogExtensions
{
    public static Style DialogStyle => (Style)Application.Current.Resources["DefaultContentDialogStyle"];

    public static Task<ContentDialogResult> ShowThemedAsync(this ContentDialog dialog)
    {
        dialog.Style ??= DialogStyle;
        if (dialog.XamlRoot?.Content is FrameworkElement root)
        {
            dialog.RequestedTheme = root.ActualTheme;
        }

        return dialog.ShowAsync().AsTask();
    }
}

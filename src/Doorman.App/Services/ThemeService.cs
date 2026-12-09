using Doorman.Core;
using Microsoft.UI.Xaml;

namespace Doorman.App.Services;

/// <summary>Applies the Sistema/Claro/Escuro choice to the window's root element. Used by the Settings screen too.</summary>
public sealed class ThemeService
{
    private FrameworkElement? _root;

    /// <summary>Sets the element whose RequestedTheme is changed (the main window's root grid).</summary>
    public void Attach(FrameworkElement root) => _root = root;

    public void Apply(AppTheme theme)
    {
        if (_root is null)
        {
            return;
        }

        _root.RequestedTheme = theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }
}

using Doorman.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.Views.Shared;

/// <summary>Small converters and theme lookups shared by the Connections, Permissions and Clients screens.</summary>
public static class UiBindings
{
    public static Visibility TextToVisibility(string? text) =>
        string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Fill of the environment badge: Development green, Staging amber, Production red.</summary>
    public static Brush EnvironmentBackground(EnvironmentKind kind) =>
        ViewModels.Formatting.Brush(kind switch
        {
            EnvironmentKind.Development => "DoormanSuccessBackgroundBrush",
            EnvironmentKind.Staging => "DoormanCautionBackgroundBrush",
            _ => "DoormanCriticalBackgroundBrush",
        });

    /// <summary>Text colour of the environment badge, matching <see cref="EnvironmentBackground"/>.</summary>
    public static Brush EnvironmentForeground(EnvironmentKind kind) =>
        ViewModels.Formatting.Brush(kind switch
        {
            EnvironmentKind.Development => "DoormanSuccessBrush",
            EnvironmentKind.Staging => "DoormanCautionBrush",
            _ => "DoormanCriticalBrush",
        });
}

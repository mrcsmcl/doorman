using Doorman.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.Views;

/// <summary>Small static helpers used by x:Bind function bindings in the XAML.</summary>
public static class ViewHelpers
{
    public static Visibility ToVisibility(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility ToInverseVisibility(bool visible) => visible ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Visible when none of them is true: the empty state of a page with several sections.</summary>
    public static Visibility ToVisibilityWhenNone(bool first, bool second, bool third, bool fourth) =>
        ToVisibility(!(first || second || third || fourth));

    /// <summary>Theme-aware status color (green, amber, gray, red) for the status dot.</summary>
    public static Brush StatusBrush(AppStatusKind kind)
    {
        var key = kind switch
        {
            AppStatusKind.Active => "DoormanSuccessBrush",
            AppStatusKind.Locked => "DoormanNeutralBrush",
            AppStatusKind.ServerStopped => "DoormanCriticalBrush",
            _ => "DoormanCautionBrush",
        };
        return Formatting.Brush(key);
    }
}

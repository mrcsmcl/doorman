using Microsoft.UI.Xaml;

namespace Doorman.App.Views;

/// <summary>What a page puts in the title row of the shell.</summary>
public sealed partial class PageHeader : DependencyObject
{
    /// <summary>The page's own buttons. They stay bound to the page; the shell only shows them.</summary>
    public static readonly DependencyProperty ActionsProperty = DependencyProperty.RegisterAttached(
        "Actions", typeof(UIElement), typeof(PageHeader), new PropertyMetadata(null));

    public static UIElement? GetActions(DependencyObject page) => (UIElement?)page.GetValue(ActionsProperty);

    public static void SetActions(DependencyObject page, UIElement? value) => page.SetValue(ActionsProperty, value);
}

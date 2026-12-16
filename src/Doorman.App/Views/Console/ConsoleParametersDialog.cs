using System.Globalization;
using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>
/// Asks the values of the parameters (<c>:nome</c> / <c>@nome</c>) of what is about to run: type, value or Nulo. The values
/// are converted here and always bound by the provider, never written into the SQL. What was typed is remembered by name
/// while the app runs (never saved).
/// </summary>
internal sealed partial class ConsoleParametersDialog : ContentDialog
{
    private static readonly SavedQueryParameterType[] TypeOrder =
        [SavedQueryParameterType.Text, SavedQueryParameterType.Number, SavedQueryParameterType.Date];

    private static readonly string[] DateFormats =
    [
        "dd/MM/yyyy",
        "dd/MM/yyyy HH:mm",
        "dd/MM/yyyy HH:mm:ss",
        "yyyy-MM-dd",
        "yyyy-MM-dd HH:mm",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss",
    ];

    private readonly List<Row> _rows = [];
    private readonly TextBlock _error;
    private readonly IDictionary<string, ConsoleParameterValue> _remembered;

    public ConsoleParametersDialog(IReadOnlyList<string> names, IDictionary<string, ConsoleParameterValue> remembered)
    {
        _remembered = remembered;
        Title = Loc.Get("Console", "ParametersTitle");
        PrimaryButtonText = Loc.Get("Console", "ParametersRun");
        CloseButtonText = Loc.Get("Console", "ParametersCancel");
        DefaultButton = ContentDialogButton.Primary;

        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 200 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var typeLabels = new[]
        {
            Loc.Get("Console", "ParameterTypeText"),
            Loc.Get("Console", "ParameterTypeNumber"),
            Loc.Get("Console", "ParameterTypeDate"),
        };
        for (var i = 0; i < names.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            remembered.TryGetValue(names[i], out var last);
            var row = new Row(
                names[i],
                new ComboBox { ItemsSource = typeLabels, SelectedIndex = Math.Max(0, Array.IndexOf(TypeOrder, last?.Type ?? SavedQueryParameterType.Text)) },
                new TextBox { Text = last?.Text ?? "", FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono") },
                new CheckBox { Content = Loc.Get("Console", "ParameterNull"), IsChecked = last?.IsNull == true, MinWidth = 0 });
            row.Value.IsEnabled = row.Null.IsChecked != true;
            row.Null.Checked += (_, _) => row.Value.IsEnabled = false;
            row.Null.Unchecked += (_, _) => row.Value.IsEnabled = true;
            AutomationName(row.Type, names[i]);
            AutomationName(row.Value, names[i]);

            var label = new TextBlock { Text = names[i], VerticalAlignment = VerticalAlignment.Center, FontFamily = row.Value.FontFamily };
            Place(grid, label, i, 0);
            Place(grid, row.Type, i, 1);
            Place(grid, row.Value, i, 2);
            Place(grid, row.Null, i, 3);
            _rows.Add(row);
        }

        _error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var brush)
            && brush is Microsoft.UI.Xaml.Media.Brush critical)
        {
            _error.Foreground = critical;
        }

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = Loc.Get("Console", "ParametersText"), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new ScrollViewer { Content = grid, MaxHeight = 360 });
        panel.Children.Add(_error);
        Content = panel;
        PrimaryButtonClick += OnPrimary;
    }

    /// <summary>The typed values, after <see cref="ContentDialogResult.Primary"/>.</summary>
    public IReadOnlyDictionary<string, object?>? Values { get; private set; }

    /// <summary>A value as typed, in the given type; false when it does not fit (number in pt-BR or with ".", date dd/MM/aaaa).</summary>
    internal static bool TryConvert(SavedQueryParameterType type, string text, out object? value)
    {
        value = null;
        var trimmed = text.Trim();
        switch (type)
        {
            case SavedQueryParameterType.Text:
                value = text;
                return true;

            case SavedQueryParameterType.Number:
                var culture = trimmed.Contains(',', StringComparison.Ordinal) ? Formatting.Culture : CultureInfo.InvariantCulture;
                if (!decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, culture, out var number))
                {
                    return false;
                }

                value = Math.Truncate(number) == number && number is >= long.MinValue and <= long.MaxValue ? (long)number : number;
                return true;

            case SavedQueryParameterType.Date:
                if (!DateTime.TryParseExact(trimmed, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    return false;
                }

                value = date;
                return true;

            default:
                return false;
        }
    }

    private static void Place(Grid grid, FrameworkElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static void AutomationName(DependencyObject element, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, name);

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _rows)
        {
            var type = TypeOrder[Math.Max(0, row.Type.SelectedIndex)];
            var isNull = row.Null.IsChecked == true;
            object? value = null;
            if (!isNull && !TryConvert(type, row.Value.Text, out value))
            {
                _error.Text = Loc.Format("Console", type == SavedQueryParameterType.Date ? "ParameterBadDate" : "ParameterBadNumber", row.Name);
                _error.Visibility = Visibility.Visible;
                row.Value.Focus(FocusState.Programmatic);
                args.Cancel = true;
                return;
            }

            values[row.Name] = value;
        }

        foreach (var row in _rows)
        {
            _remembered[row.Name] = new ConsoleParameterValue(
                TypeOrder[Math.Max(0, row.Type.SelectedIndex)], row.Value.Text, row.Null.IsChecked == true);
        }

        Values = values;
    }

    private sealed record Row(string Name, ComboBox Type, TextBox Value, CheckBox Null);
}

using Doorman.App.Services;
using Doorman.App.ViewModels;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Doorman.App.Views;

/// <summary>Histórico: the request list with filters and detail, the Eventos tab and the CSV export.</summary>
public sealed partial class HistoryPage : Page
{
    public HistoryPage()
    {
        ViewModel = App.Current.Services.Get<HistoryViewModel>();
        InitializeComponent();
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        Unloaded += (_, _) => ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        Loaded += (_, _) => _ = ViewModel.InitializeAsync();
    }

    private bool? _fullTable;

    public HistoryViewModel ViewModel { get; }

    private void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var showEvents = sender.SelectedItem == EventsTab;
        QueriesPanel.Visibility = showEvents ? Visibility.Collapsed : Visibility.Visible;
        EventsPanel.Visibility = showEvents ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        _ = ViewModel.ApplyAsync();

    /// <summary>The full table (with tool, duration and rows) needs about this much width; below it the compact one is used.</summary>
    private const double FullTableMinWidth = 860;

    private void TableCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var full = e.NewSize.Width >= FullTableMinWidth;
        if (_fullTable == full)
        {
            return;
        }

        _fullTable = full;
        FullHeader.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
        CompactHeader.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        EntriesList.ItemTemplate = (DataTemplate)Resources[full ? "EntryRowFullTemplate" : "EntryRowCompactTemplate"];
    }

    /// <summary>A new selection always shows the top of the detail pane.</summary>
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HistoryViewModel.SelectedEntry))
        {
            DetailScroll.ChangeView(null, 0, null, true);
        }
    }

    private void CloseDetail_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectedEntry = null;
        EntriesList.Focus(FocusState.Programmatic);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var (fileName, content) = await ViewModel.BuildExportAsync();

        var picker = new FileSavePicker
        {
            SuggestedFileName = Path.GetFileNameWithoutExtension(fileName),
        };
        picker.FileTypeChoices.Add(Loc.Get("History", "CsvFileType"), new List<string> { ".csv" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));

        var file = await picker.PickSaveFileAsync();
        if (file is not null)
        {
            await FileIO.WriteBytesAsync(file, content);
        }
    }
}

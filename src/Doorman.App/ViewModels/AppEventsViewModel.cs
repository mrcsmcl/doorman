using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>State of the Eventos tab of the Histórico: the app's own log, filtered by type and date.</summary>
public sealed partial class AppEventsViewModel : ObservableObject
{
    private const int PageSize = 100;

    private readonly IEventLog _events;
    private int _version;
    private bool _ready;

    public AppEventsViewModel(IEventLog events)
    {
        _events = events;
        FromDate = new DateTimeOffset(DateTime.Today.AddDays(-6));
        ToDate = new DateTimeOffset(DateTime.Today);

        TypeOptions.Add(new FilterOption<AppEventType?>(null, Loc.Get("History", "AllEventTypes")));
        foreach (var type in Enum.GetValues<AppEventType>().OrderBy(type => Loc.Enum(type)))
        {
            TypeOptions.Add(new FilterOption<AppEventType?>(type, Loc.Enum(type)));
        }

        SelectedType = TypeOptions[0];
        _ready = true;
    }

    public ObservableCollection<FilterOption<AppEventType?>> TypeOptions { get; } = [];

    public ObservableCollection<AppEventItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial DateTimeOffset? FromDate { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? ToDate { get; set; }

    [ObservableProperty]
    public partial FilterOption<AppEventType?>? SelectedType { get; set; }

    [ObservableProperty]
    public partial string ResultsText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial bool HasItems { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    partial void OnFromDateChanged(DateTimeOffset? value) => Filtered();

    partial void OnToDateChanged(DateTimeOffset? value) => Filtered();

    partial void OnSelectedTypeChanged(FilterOption<AppEventType?>? value) => Filtered();

    /// <summary>Loads the first page for the current filters.</summary>
    public async Task ApplyAsync()
    {
        var version = ++_version;
        var from = LocalStart(FromDate);
        var to = ToDate is { } last ? LocalStart(last).AddDays(1) : (DateTimeOffset?)null;
        var type = SelectedType?.Value;
        IsLoading = true;
        try
        {
            var page = await Task.Run(() => _events.Query(from, to, type, 0, PageSize));
            if (version != _version)
            {
                return;
            }

            Items.Clear();
            foreach (var appEvent in page)
            {
                Items.Add(new AppEventItemViewModel(appEvent));
            }

            Show(page.Count);
        }
        finally
        {
            if (version == _version)
            {
                IsLoading = false;
            }
        }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        var version = _version;
        var from = LocalStart(FromDate);
        var to = ToDate is { } last ? LocalStart(last).AddDays(1) : (DateTimeOffset?)null;
        var type = SelectedType?.Value;
        var skip = Items.Count;
        IsLoading = true;
        try
        {
            var page = await Task.Run(() => _events.Query(from, to, type, skip, PageSize));
            if (version != _version)
            {
                return;
            }

            foreach (var appEvent in page)
            {
                Items.Add(new AppEventItemViewModel(appEvent));
            }

            Show(page.Count);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Start of a calendar day in local time (the dates from the pickers are local midnights).</summary>
    internal static DateTimeOffset LocalStart(DateTimeOffset? day) =>
        new((day ?? DateTimeOffset.Now).ToLocalTime().Date);

    private void Filtered()
    {
        if (_ready)
        {
            _ = ApplyAsync();
        }
    }

    private void Show(int lastPageCount)
    {
        HasItems = Items.Count > 0;
        HasMore = lastPageCount == PageSize;
        ResultsText = Loc.Format("History", "EventsShowing", Items.Count.ToString(Formatting.Culture));
    }
}

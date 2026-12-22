using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Windows.ApplicationModel.DataTransfer;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the Histórico screen: the request list with its filters, the detail pane (decrypted SQL and error),
/// the CSV export and the Eventos tab. Queries run off the UI thread; a newer filter change makes older results
/// be dropped. The SQL search decrypts the most recent matching requests in memory (PLAN section 10).
/// </summary>
public sealed partial class HistoryViewModel : ObservableObject
{
    private const int PageSize = 100;
    private const int SearchLimit = 5000;
    private const int ExportPageSize = 500;

    private readonly IHistoryRepository _history;
    private readonly IConnectionRepository _connections;
    private readonly IClientRepository _clients;
    private readonly IVault _vault;
    private int _version;
    private bool _suppressFilters = true;
    private bool _initialized;

    public HistoryViewModel(
        IHistoryRepository history,
        IConnectionRepository connections,
        IClientRepository clients,
        IVault vault,
        IEventLog events)
    {
        _history = history;
        _connections = connections;
        _clients = clients;
        _vault = vault;
        Events = new AppEventsViewModel(events);

        FromDate = new DateTimeOffset(DateTime.Today.AddDays(-6));
        ToDate = new DateTimeOffset(DateTime.Today);

        ConnectionOptions.Add(new FilterOption<Guid?>(null, Loc.Get("History", "AllConnections")));
        ClientOptions.Add(new FilterOption<Guid?>(null, Loc.Get("History", "AllClients")));
        OutcomeOptions.Add(new FilterOption<RequestOutcome?>(null, Loc.Get("History", "AllOutcomes")));
        foreach (var outcome in Enum.GetValues<RequestOutcome>())
        {
            OutcomeOptions.Add(new FilterOption<RequestOutcome?>(outcome, Loc.Enum(outcome)));
        }

        SelectedConnection = ConnectionOptions[0];
        SelectedClient = ClientOptions[0];
        SelectedOutcome = OutcomeOptions[0];
        _suppressFilters = false;
    }

    public AppEventsViewModel Events { get; }

    public ObservableCollection<FilterOption<Guid?>> ConnectionOptions { get; } = [];

    public ObservableCollection<FilterOption<Guid?>> ClientOptions { get; } = [];

    public ObservableCollection<FilterOption<RequestOutcome?>> OutcomeOptions { get; } = [];

    public ObservableCollection<HistoryEntryItemViewModel> Entries { get; } = [];

    [ObservableProperty]
    public partial DateTimeOffset? FromDate { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? ToDate { get; set; }

    [ObservableProperty]
    public partial FilterOption<Guid?>? SelectedConnection { get; set; }

    [ObservableProperty]
    public partial FilterOption<Guid?>? SelectedClient { get; set; }

    [ObservableProperty]
    public partial FilterOption<RequestOutcome?>? SelectedOutcome { get; set; }

    /// <summary>Text searched in the decrypted SQL. Applied when the search box is submitted (Enter or the magnifier).</summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial string ResultsText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasEntries { get; set; }

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial HistoryEntryItemViewModel? SelectedEntry { get; set; }

    [ObservableProperty]
    public partial bool HasDetail { get; set; }

    /// <summary>SQL of the selected request, decrypted; a dash when there is none.</summary>
    [ObservableProperty]
    public partial string DetailSql { get; set; } = "";

    /// <summary>Database error of the selected request, decrypted; a dash when there is none.</summary>
    [ObservableProperty]
    public partial string DetailError { get; set; } = "";

    /// <summary>True when the selected request has a stored database error, so the pane shows the "Erro do banco" section.</summary>
    [ObservableProperty]
    public partial bool HasDetailError { get; set; }

    partial void OnFromDateChanged(DateTimeOffset? value) => FiltersChanged();

    partial void OnToDateChanged(DateTimeOffset? value) => FiltersChanged();

    partial void OnSelectedConnectionChanged(FilterOption<Guid?>? value) => FiltersChanged();

    partial void OnSelectedClientChanged(FilterOption<Guid?>? value) => FiltersChanged();

    partial void OnSelectedOutcomeChanged(FilterOption<RequestOutcome?>? value) => FiltersChanged();

    partial void OnSelectedEntryChanged(HistoryEntryItemViewModel? value) => ShowDetail(value);

    /// <summary>Loads the filter choices and the first page. Called once when the screen opens.</summary>
    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await RebuildOptionsAsync();
        await ApplyAsync();
        await Events.ApplyAsync();
    }

    /// <summary>Loads the first page of requests for the current filters, or the search matches.</summary>
    public async Task ApplyAsync()
    {
        var version = ++_version;
        var search = SearchText.Trim();
        IsLoading = true;
        try
        {
            if (search.Length > 0)
            {
                var filter = BuildFilter(0, SearchLimit);
                var (scanned, matches) = await Task.Run(() =>
                {
                    var page = _history.Query(filter);
                    return (page.Items.Count, page.Items.Where(entry => MatchesSearch(entry, search)).ToList());
                });
                if (version != _version)
                {
                    return;
                }

                ReplaceEntries(matches, searchMode: true, scanned);
            }
            else
            {
                var filter = BuildFilter(0, PageSize);
                var page = await Task.Run(() => _history.Query(filter));
                if (version != _version)
                {
                    return;
                }

                ReplaceEntries(page.Items, searchMode: false, page.TotalCount);
            }
        }
        finally
        {
            if (version == _version)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>Back to the opening filters (last seven days, everything else off) and a single reload.</summary>
    [RelayCommand]
    private async Task ClearFiltersAsync()
    {
        _suppressFilters = true;
        try
        {
            FromDate = new DateTimeOffset(DateTime.Today.AddDays(-6));
            ToDate = new DateTimeOffset(DateTime.Today);
            SelectedConnection = ConnectionOptions[0];
            SelectedClient = ClientOptions[0];
            SelectedOutcome = OutcomeOptions[0];
            SearchText = "";
        }
        finally
        {
            _suppressFilters = false;
        }

        await ApplyAsync();
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        var version = _version;
        var filter = BuildFilter(Entries.Count, PageSize);
        IsLoading = true;
        try
        {
            var page = await Task.Run(() => _history.Query(filter));
            if (version != _version)
            {
                return;
            }

            foreach (var entry in page.Items)
            {
                Entries.Add(new HistoryEntryItemViewModel(entry));
            }

            HasMore = Entries.Count < page.TotalCount;
            HasEntries = Entries.Count > 0;
            ResultsText = Loc.Format("History", "ShowingCount", Entries.Count.ToString(Formatting.Culture), page.TotalCount.ToString(Formatting.Culture));
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Copies the decrypted SQL of the selected request to the clipboard.</summary>
    [RelayCommand]
    private void CopySql()
    {
        var package = new DataPackage();
        package.SetText(DetailSql);
        Clipboard.SetContent(package);
    }

    /// <summary>
    /// Everything that matches the current filters (not only the loaded page) as a UTF-8 CSV with BOM, ';' separated,
    /// every field quoted, decrypted SQL and error. Built off the UI thread.
    /// </summary>
    public async Task<(string FileName, byte[] Content)> BuildExportAsync()
    {
        var search = SearchText.Trim();
        var filter = BuildFilter(0, PageSize);
        var headers = new[]
        {
            Loc.Get("History", "CsvDate"),
            Loc.Get("History", "CsvClient"),
            Loc.Get("History", "CsvConnection"),
            Loc.Get("History", "CsvTool"),
            Loc.Get("History", "CsvOperations"),
            Loc.Get("History", "CsvOutcome"),
            Loc.Get("History", "CsvReason"),
            Loc.Get("History", "CsvReasonDetail"),
            Loc.Get("History", "CsvDuration"),
            Loc.Get("History", "CsvRows"),
            Loc.Get("History", "CsvAffectedRows"),
            Loc.Get("History", "CsvSql"),
            Loc.Get("History", "CsvError"),
            Loc.Get("History", "LabelProvider/Text"),
            Loc.Get("History", "LabelModel/Text"),
            Loc.Get("History", "CsvSent"),
            Loc.Get("History", "CsvReceived"),
            Loc.Get("History", "CsvCost"),
        };

        var content = await Task.Run(() => BuildCsv(search, filter, headers));
        var fileName = $"doorman-consultas-{DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)}.csv";
        return (fileName, content);
    }

    private byte[] BuildCsv(string search, HistoryFilter filter, IReadOnlyList<string> headers)
    {
        var entries = new List<HistoryEntry>();
        if (search.Length > 0)
        {
            var scanned = _history.Query(filter with { Skip = 0, Take = SearchLimit });
            entries.AddRange(scanned.Items.Where(entry => MatchesSearch(entry, search)));
        }
        else
        {
            var skip = 0;
            while (true)
            {
                var page = _history.Query(filter with { Skip = skip, Take = ExportPageSize });
                entries.AddRange(page.Items);
                skip += page.Items.Count;
                if (page.Items.Count == 0 || skip >= page.TotalCount)
                {
                    break;
                }
            }
        }

        var lines = new List<string> { string.Join(';', headers.Select(Quote)) };
        foreach (var entry in entries)
        {
            string?[] fields =
            [
                Formatting.LongDateTime(entry.Timestamp),
                entry.ClientName,
                entry.ConnectionName,
                entry.Tool,
                Formatting.Operations(entry.Operations),
                Loc.Enum(entry.Outcome),
                entry.Reason is { } reason ? Loc.Enum(reason) : null,
                Formatting.ReasonDetail(entry),
                entry.DurationMs?.ToString(CultureInfo.InvariantCulture),
                entry.RowCount?.ToString(CultureInfo.InvariantCulture),
                entry.AffectedRows?.ToString(CultureInfo.InvariantCulture),
                TryDecrypt(entry.EncryptedSql),
                TryDecrypt(entry.EncryptedError),
                entry.Assistant is { } usage ? Loc.Enum(usage.Provider) : null,
                entry.Assistant?.Model,
                entry.Assistant?.InputChars.ToString(CultureInfo.InvariantCulture),
                entry.Assistant?.OutputChars.ToString(CultureInfo.InvariantCulture),
                entry.Assistant?.EstimatedCostUsd?.ToString("0.######", CultureInfo.InvariantCulture),
            ];
            lines.Add(string.Join(';', fields.Select(Quote)));
        }

        // UTF-8 with BOM, so Excel reads the accents correctly; CRLF line endings.
        var body = Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");
        return [.. Encoding.UTF8.GetPreamble(), .. body];
    }

    private static string Quote(string? value) => "\"" + (value ?? "").Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private void FiltersChanged()
    {
        if (_initialized && !_suppressFilters)
        {
            _ = ApplyAsync();
        }
    }

    private async Task RebuildOptionsAsync()
    {
        var connections = _connections.GetAll();
        var clients = _clients.GetAll();

        // Names seen in the history also appear as choices, so a connection or client that was deleted can still be filtered.
        var seen = await Task.Run(() => _history.Query(new HistoryFilter { Take = SearchLimit }).Items
            .Select(entry => (entry.ConnectionId, entry.ConnectionName, entry.ClientId, entry.ClientName))
            .ToList());

        var connectionNames = new Dictionary<Guid, string>();
        foreach (var connection in connections)
        {
            connectionNames[connection.Id] = connection.Name;
        }

        foreach (var (id, name, _, _) in seen)
        {
            if (id is { } value && name is not null)
            {
                connectionNames.TryAdd(value, name);
            }
        }

        var clientNames = new Dictionary<Guid, string>();
        foreach (var client in clients)
        {
            clientNames[client.Id] = client.Name;
        }

        foreach (var (_, _, id, name) in seen)
        {
            if (id is { } value)
            {
                clientNames.TryAdd(value, name);
            }
        }

        var previousConnection = SelectedConnection?.Value;
        var previousClient = SelectedClient?.Value;

        _suppressFilters = true;
        try
        {
            ReplaceOptions(ConnectionOptions, Loc.Get("History", "AllConnections"), connectionNames);
            ReplaceOptions(ClientOptions, Loc.Get("History", "AllClients"), clientNames);
            SelectedConnection = ConnectionOptions.FirstOrDefault(option => option.Value == previousConnection) ?? ConnectionOptions[0];
            SelectedClient = ClientOptions.FirstOrDefault(option => option.Value == previousClient) ?? ClientOptions[0];
        }
        finally
        {
            _suppressFilters = false;
        }
    }

    private static void ReplaceOptions(ObservableCollection<FilterOption<Guid?>> options, string allText, Dictionary<Guid, string> names)
    {
        options.Clear();
        options.Add(new FilterOption<Guid?>(null, allText));
        foreach (var (id, name) in names.OrderBy(pair => pair.Value, StringComparer.CurrentCultureIgnoreCase))
        {
            options.Add(new FilterOption<Guid?>(id, name));
        }
    }

    private HistoryFilter BuildFilter(int skip, int take) => new()
    {
        From = LocalStart(FromDate),
        To = ToDate is { } last ? LocalStart(last).AddDays(1) : null,
        ConnectionId = SelectedConnection?.Value,
        ClientId = SelectedClient?.Value,
        Outcome = SelectedOutcome?.Value,
        Skip = skip,
        Take = take,
    };

    private void ReplaceEntries(IReadOnlyList<HistoryEntry> entries, bool searchMode, int count)
    {
        Entries.Clear();
        foreach (var entry in entries)
        {
            Entries.Add(new HistoryEntryItemViewModel(entry));
        }

        SelectedEntry = null;
        HasEntries = Entries.Count > 0;
        HasMore = !searchMode && Entries.Count < count;
        ResultsText = searchMode
            ? Loc.Format("History", "SearchResults", Entries.Count.ToString(Formatting.Culture), count.ToString(Formatting.Culture))
            : Loc.Format("History", "ShowingCount", Entries.Count.ToString(Formatting.Culture), count.ToString(Formatting.Culture));
    }

    private void ShowDetail(HistoryEntryItemViewModel? item)
    {
        HasDetail = item is not null;
        HasDetailError = item?.Entry.EncryptedError is not null;
        if (item is null)
        {
            DetailSql = "";
            DetailError = "";
            return;
        }

        DetailSql = DecryptOrFallback(item.Entry.EncryptedSql);
        DetailError = DecryptOrFallback(item.Entry.EncryptedError);
    }

    /// <summary>Text of an encrypted field: a dash when it is empty, a message when it cannot be read.</summary>
    private string DecryptOrFallback(byte[]? encrypted)
    {
        if (encrypted is null)
        {
            return Formatting.Dash;
        }

        return TryDecrypt(encrypted) ?? Loc.Get("History", "DecryptFailed");
    }

    private string? TryDecrypt(byte[]? encrypted)
    {
        if (encrypted is null)
        {
            return null;
        }

        try
        {
            return _vault.Decrypt(encrypted);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // The vault is locked: nothing can be shown.
            return null;
        }
    }

    private bool MatchesSearch(HistoryEntry entry, string search) =>
        TryDecrypt(entry.EncryptedSql)?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;

    private static DateTimeOffset LocalStart(DateTimeOffset? day) => AppEventsViewModel.LocalStart(day);
}

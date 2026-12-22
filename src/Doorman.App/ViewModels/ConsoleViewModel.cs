using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Doorman.Gateway;
using Doorman.Providers;
using Doorman.SqlAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Doorman.App.ViewModels;

/// <summary>One connection in the Console's picker: name, engine and the environment badge.</summary>
public sealed class ConsoleConnectionItem
{
    internal ConsoleConnectionItem(ConnectionProfile profile)
    {
        Id = profile.Id;
        Name = profile.Name;
        Kind = profile.Kind;
        Environment = profile.Environment;
        KindText = Loc.Enum(profile.Kind);
        EnvironmentText = Loc.Enum(profile.Environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(profile.Environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(profile.Environment);
    }

    public Guid Id { get; }

    public string Name { get; }

    public DatabaseKind Kind { get; }

    public EnvironmentKind Environment { get; }

    public string KindText { get; }

    public string EnvironmentText { get; }

    public Brush EnvironmentBackground { get; }

    public Brush EnvironmentForeground { get; }

    public bool IsProduction => Environment == EnvironmentKind.Production;

    /// <summary>What the page may know about it (no address, user or password).</summary>
    internal ConsoleConnectionView ToView() => new(Name, Kind, Environment);
}

/// <summary>One editor tab in the WinUI tab strip; the text lives in the page's editor and in <see cref="ConsoleDocument"/>.</summary>
public sealed partial class ConsoleTabItem : ObservableObject
{
    internal ConsoleTabItem(ConsoleDocument document)
    {
        Document = document;
        Refresh();
    }

    internal ConsoleDocument Document { get; }

    public string Id => Document.Id;

    /// <summary>The title, with "•" while there are changes not saved.</summary>
    [ObservableProperty]
    public partial string Header { get; set; } = "";

    /// <summary>The file, for the tooltip; the title for a script never saved.</summary>
    [ObservableProperty]
    public partial string Location { get; set; } = "";

    internal void Refresh()
    {
        Header = Document.IsDirty ? Document.Title + " •" : Document.Title;
        Location = Document.Path ?? Document.Title;
    }
}

/// <summary>A value typed for a parameter, remembered by name while the app runs (never saved).</summary>
internal sealed record ConsoleParameterValue(SavedQueryParameterType Type, string Text, bool IsNull);

/// <summary>What the owner chose about a tab with changes not saved.</summary>
internal enum UnsavedAnswer
{
    Save,
    Discard,
    Cancel,
}

/// <summary>The dialogs of the Console, shown by the page.</summary>
internal interface IConsoleDialogs
{
    /// <summary>Values for the parameters, typed and ready to bind; null when the owner cancelled.</summary>
    Task<IReadOnlyDictionary<string, object?>?> AskParametersAsync(
        IReadOnlyList<string> names, IDictionary<string, ConsoleParameterValue> remembered);

    Task<UnsavedAnswer> AskUnsavedAsync(string title);

    /// <summary>"Salvar como consulta": the saved-query dialog filled with the SQL and the connection.</summary>
    Task SaveAsQueryAsync(string sql, Guid connectionId, DatabaseKind kind);

    Task ShowMessageAsync(string title, string text);

    /// <summary>"Revelar": true when the owner confirms showing the column's values.</summary>
    Task<bool> ConfirmRevealAsync(string column);

    /// <summary>"Revisar e salvar": the SQL that will run (values go as parameters); true to save.</summary>
    Task<bool> ReviewEditsAsync(ConsoleEditBatch batch);
}

/// <summary>A result set of a tab, kept whole for "Buscar mais", copy and export; the page only shows it.</summary>
internal sealed class ConsoleResultSet
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required QueryResult Data { get; set; }

    /// <summary>The statement that produced it, run again by "Buscar mais".</summary>
    public required string StatementText { get; init; }

    public required Guid ConnectionId { get; init; }

    /// <summary>The engine of the connection that produced it (the picker may change meanwhile).</summary>
    public required DatabaseKind Kind { get; init; }

    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();

    /// <summary>Only a plain read that hit the row limit is run again for more rows.</summary>
    public bool CanFetchMore { get; set; }

    /// <summary>How the grid may edit it (null: not single-table, or not checked yet).</summary>
    public ConsoleEditPlan? Edit { get; set; }

    /// <summary>Token of the last edit description sent to the page; changes sent with another one are stale.</summary>
    public string EditToken { get; set; } = "";
}

/// <summary>
/// State of the Console page (phases 4.0 to 4.3): the connection picker, editor tabs backed by .sql files (kept by
/// <see cref="ConsoleWorkspace"/>), running with Cancel, results kept for "Buscar mais", export and copy, parameters, plan and
/// format; masked columns revealed per tab and connection; editing single-table results in the grid (the page keeps the
/// pending changes, this model checks them against the result it holds, saves them and reads the rows again). The page owns the WebView2 and the dialogs: it hands every web message to <see cref="HandlePageMessage"/> and posts
/// what <see cref="MessageForPage"/> raises. Every message is validated by <see cref="ConsoleBridge"/>.
/// </summary>
/// <remarks>The manual transaction mode is in ConsoleViewModel.Transactions.cs; suggestions and marks, in ConsoleViewModel.Completion.cs.</remarks>
public sealed partial class ConsoleViewModel : ObservableObject, IDisposable
{
    /// <summary>Messages posted before giving the UI thread a turn, while a large result streams to the page.</summary>
    private const int MessagesPerTurn = 16;

    private readonly IConnectionRepository _connections;
    private readonly ConsoleService _console;
    private readonly ConsoleCatalog _catalog;
    private readonly ConsoleWorkspace _workspace;
    private readonly ISettingsStore _settings;
    private readonly ILogger<ConsoleViewModel> _logger;
    private readonly DispatcherQueue _dispatcher;
    private readonly ThrottledAction _saveSession;
    private readonly ConsoleTextAssembler _assembler = new();
    private readonly Dictionary<string, List<ConsoleResultSet>> _results = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Tab, Guid Connection), HashSet<string>> _revealed = [];
    private readonly List<ConsoleRowChange> _editChanges = [];
    private (string Tab, string Result, string Token, int Parts)? _editKey;
    private int _editNext;
    private int _nextToken;
    private CancellationTokenSource? _running;
    private int _nextResult;
    private bool _pageReady;
    private bool _dark;
    private bool _initialized;
    private bool _disposed;
    private bool _reloading;

    public ConsoleViewModel(
        IConnectionRepository connections,
        ConsoleService console,
        ConsoleCatalog catalog,
        ConsoleWorkspace workspace,
        ISettingsStore settings,
        ILogger<ConsoleViewModel> logger)
    {
        _connections = connections;
        _console = console;
        _catalog = catalog;
        _workspace = workspace;
        _settings = settings;
        _logger = logger;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _saveSession = new ThrottledAction(_dispatcher, TimeSpan.FromSeconds(2), _workspace.Save);
        _connections.Changed += OnConnectionsChanged;
        IsRuntimeMissing = !ConsoleWebView.IsRuntimeAvailable();
        StartTransactions();
        StartCompletion();
        Reload();
    }

    /// <summary>Raised with a serialized message the page must receive.</summary>
    public event EventHandler<string>? MessageForPage;

    /// <summary>Set by the page before <see cref="InitializeAsync"/>.</summary>
    internal IConsoleDialogs? Dialogs { get; set; }

    public ObservableCollection<ConsoleConnectionItem> Connections { get; } = [];

    public ObservableCollection<ConsoleTabItem> Tabs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProduction))]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    public partial ConsoleConnectionItem? SelectedConnection { get; set; }

    [ObservableProperty]
    public partial ConsoleTabItem? SelectedTab { get; set; }

    /// <summary>The red banner: the selected connection is production (writes ask first).</summary>
    public bool IsProduction => SelectedConnection?.IsProduction == true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoConnections))]
    [NotifyPropertyChangedFor(nameof(CanSwitchConnection))]
    public partial bool HasConnections { get; set; }

    public bool NoConnections => !HasConnections;

    /// <summary>The WebView2 runtime is not installed: the page shows a message instead of the browser.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBrowser))]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool IsRuntimeMissing { get; set; }

    /// <summary>The browser could not start (runtime present but failing).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsBrowser))]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool HasBrowserError { get; set; }

    public bool ShowsBrowser => !IsRuntimeMissing && !HasBrowserError;

    /// <summary>Something runs (a query, "Buscar mais" or a plan): Run is off, Cancel is on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    [NotifyPropertyChangedFor(nameof(CanEndTransaction))]
    [NotifyPropertyChangedFor(nameof(CanChangeMode))]
    [NotifyPropertyChangedFor(nameof(CanSwitchConnection))]
    public partial bool IsRunning { get; set; }

    /// <summary>The editor answered: its commands can be used.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool IsPageReady { get; set; }

    public bool CanRun => !IsRunning && !IsLeaving && SelectedConnection is not null && ShowsBrowser && IsPageReady;

    public bool CanEdit => ShowsBrowser && IsPageReady;

    /// <summary>Loads the tabs (once per run of the app) and the saved queries waiting to open. Called by the page once.</summary>
    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await _workspace.LoadAsync();
        if (_disposed)
        {
            return;
        }

        var opened = _workspace.TakePendingOpens()
            .Select(request =>
            {
                _workspace.ConnectionId = request.ConnectionId;
                return _workspace.NewScript(request.Title, request.Sql);
            })
            .ToArray();
        if (_workspace.Documents.Count == 0)
        {
            _workspace.NewScript();
        }

        foreach (var document in _workspace.Documents)
        {
            Tabs.Add(new ConsoleTabItem(document));
        }

        var active = opened.LastOrDefault()?.Id ?? _workspace.ActiveId;
        SelectedTab = Tabs.FirstOrDefault(tab => tab.Id == active) ?? Tabs[0];
        if (_workspace.ConnectionId is { } connectionId && Connections.FirstOrDefault(item => item.Id == connectionId) is { } connection)
        {
            SelectedConnection = connection;
        }

        _workspace.Save();
    }

    /// <summary>Called by the page with the text of a web message from the Console origin.</summary>
    public void HandlePageMessage(string? json)
    {
        if (!ConsoleBridge.TryParse(json, out var message, out var error, out var id))
        {
            Send(new ConsoleHostError(id, error ?? ConsoleBridge.InvalidMessage));
            return;
        }

        switch (message)
        {
            case ConsolePageReady:
                OnPageReady();
                break;

            case ConsolePageEcho echo:
                Send(new ConsoleHostEcho(echo.Id, echo.Text));
                break;

            case ConsolePageText part:
                OnText(part);
                break;

            case ConsolePageRun run:
                _ = RunAsync(run);
                break;

            case ConsolePageExplain explain:
                _ = ExplainAsync(explain);
                break;

            case ConsolePageCancel:
                CancelRun();
                break;

            case ConsolePageCommand command:
                _ = CommandAsync(command.Name);
                break;

            case ConsolePageResultAction action:
                _ = ResultActionAsync(action);
                break;

            case ConsolePageCopyRows copy:
                CopyRows(copy.Tab, copy.Result, copy.From, copy.To);
                break;

            case ConsolePageEditSave save:
                OnEditSave(save);
                break;

            case ConsolePageReveal reveal:
                _ = RevealAsync(reveal);
                break;

            case ConsolePageCopyInsert insert:
                CopyAsInsert(insert);
                break;

            case ConsolePageComplete complete:
                _ = CompleteAsync(complete);
                break;
        }
    }

    /// <summary>Called by the page with the theme it shows (and whenever it changes).</summary>
    public void SetTheme(bool dark)
    {
        _dark = dark;
        if (_pageReady)
        {
            Send(new ConsoleHostTheme(null, dark));
        }
    }

    /// <summary>The page could not start the browser.</summary>
    public void ReportBrowserFailure() => HasBrowserError = true;

    /// <summary>Toolbar and shortcuts: the page answers with its latest text and the command, with its cursor and selection.</summary>
    [RelayCommand]
    private void Invoke(string action)
    {
        if (_pageReady && ConsoleBridge.InvokeActions.Contains(action, StringComparer.Ordinal))
        {
            Send(new ConsoleHostInvoke(null, action));
        }
    }

    [RelayCommand]
    private void CancelRun() => _running?.Cancel();

    [RelayCommand]
    private void NewTab()
    {
        var document = _workspace.NewScript();
        AddTab(document);
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        var path = await ConsoleFiles.PickSqlToOpenAsync();
        if (path is null || _disposed)
        {
            return;
        }

        if (_workspace.FindByPath(path) is { } open)
        {
            SelectedTab = Tabs.FirstOrDefault(tab => tab.Document == open);
            return;
        }

        ConsoleFileContent? content;
        try
        {
            content = await ConsoleFiles.ReadAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await ShowMessageAsync("FileOpenFailedTitle", "FileOpenFailedText");
            return;
        }

        if (content is null)
        {
            await ShowMessageAsync("FileTooLargeTitle", "FileTooLargeText");
            return;
        }

        // An empty script never saved gives its place to the file.
        var replaced = SelectedTab is { Document: { Path: null, Text.Length: 0 } } empty ? empty : null;
        var document = new ConsoleDocument(_workspace.NewId(), Path.GetFileName(path), path, content.Text, content.Text, content.Format);
        _workspace.Documents.Add(document);
        AddTab(document);
        if (replaced is not null)
        {
            RemoveTab(replaced);
        }
    }

    /// <summary>Closes a tab, asking first when it has changes not saved. The last tab is replaced by an empty one.</summary>
    internal async Task CloseTabAsync(ConsoleTabItem tab)
    {
        if (tab.Document.IsDirty && Dialogs is not null)
        {
            switch (await Dialogs.AskUnsavedAsync(tab.Document.Title))
            {
                case UnsavedAnswer.Cancel:
                    return;
                case UnsavedAnswer.Save:
                    if (!await SaveAsync(tab.Document, saveAs: false))
                    {
                        return;
                    }

                    break;
            }
        }

        if (_transactionTabs.Contains(tab.Id) && !await LeaveAsync(ConsoleTransactionCause.TabClose))
        {
            return;
        }

        if (Tabs.Count == 1)
        {
            AddTab(_workspace.NewScript());
        }

        RemoveTab(tab);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connections.Changed -= OnConnectionsChanged;
        _running?.Cancel();
        StopTransactions();
        StopCompletion();
        _saveSession.Stop();
        _workspace.Save();
    }

    partial void OnSelectedConnectionChanged(ConsoleConnectionItem? value)
    {
        if (!_reloading && value is not null && _console.Transaction is { } open && open.ConnectionId != value.Id)
        {
            _ = SwitchConnectionAsync(open.ConnectionId, value.Id);
            return;
        }

        if (_initialized && value is not null)
        {
            _workspace.ConnectionId = value.Id;
            _saveSession.Schedule();
        }

        SendConnection();
        PrepareNames();
    }

    partial void OnSelectedTabChanged(ConsoleTabItem? value)
    {
        if (value is null)
        {
            return;
        }

        _workspace.ActiveId = value.Id;
        _saveSession.Schedule();
        if (_pageReady)
        {
            Send(new ConsoleHostTabActivate(null, value.Id));
        }

        ScheduleCheck();
    }

    private void OnPageReady()
    {
        _pageReady = true;
        IsPageReady = true;
        Send(new ConsoleHostStrings(null, ConsoleBridge.StringKeys.ToDictionary(key => key, key => Loc.Get("Console", "Page_" + key))));
        Send(new ConsoleHostTheme(null, _dark));
        SendConnection();
        foreach (var tab in Tabs)
        {
            SendText(tab.Document, replace: false);
        }

        if (SelectedTab is { } selected)
        {
            Send(new ConsoleHostTabActivate(null, selected.Id));
        }

        Send(new ConsoleHostState(null, IsRunning));
        PrepareNames();
    }

    private void OnText(ConsolePageText part)
    {
        if (_assembler.Add(part) is not { } text || Find(part.Tab) is not { } tab)
        {
            return;
        }

        tab.Document.Text = text;
        _textIds[tab.Id] = part.Id;
        tab.Refresh();
        _saveSession.Schedule();
        ScheduleCheck();
    }

    private async Task CommandAsync(string name)
    {
        if (SelectedTab is not { } tab)
        {
            return;
        }

        switch (name)
        {
            case "save":
                await SaveAsync(tab.Document, saveAs: false);
                break;

            case "save-as":
                await SaveAsync(tab.Document, saveAs: true);
                break;

            case "format":
                Format(tab.Document);
                break;

            case "save-query":
                if (SelectedConnection is { } connection && Dialogs is not null && tab.Document.Text.Trim().Length > 0)
                {
                    await Dialogs.SaveAsQueryAsync(tab.Document.Text.Trim(), connection.Id, connection.Kind);
                }
                else if (SelectedConnection is null)
                {
                    Log(tab.Id, true, Loc.Get("Console", "LogNoConnection"));
                    Send(new ConsoleHostShow(null, tab.Id, "messages"));
                }

                break;
        }
    }

    /// <summary>Saves to the tab's file, or asks for one. False when nothing was saved.</summary>
    private async Task<bool> SaveAsync(ConsoleDocument document, bool saveAs)
    {
        var path = document.Path;
        if (path is null || saveAs)
        {
            path = await ConsoleFiles.PickSqlToSaveAsync(Path.GetFileNameWithoutExtension(document.Title));
            if (path is null)
            {
                return false;
            }
        }

        try
        {
            await ConsoleFiles.WriteAsync(path, document.Text, document.Format);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Console file not saved ({ExceptionType}).", ex.GetType().Name);
            await ShowMessageAsync("FileSaveFailedTitle", "FileSaveFailedText");
            return false;
        }

        document.Path = path;
        document.Title = Path.GetFileName(path);
        document.SavedText = document.Text;
        Find(document.Id)?.Refresh();
        _workspace.Save();
        return true;
    }

    private void Format(ConsoleDocument document)
    {
        var formatted = SqlFormatter.Format(document.Text, SelectedConnection?.Kind ?? DatabaseKind.Oracle);
        if (!string.Equals(formatted, document.Text, StringComparison.Ordinal))
        {
            // The page applies it as one edit that Ctrl+Z undoes, then sends the text back.
            SendText(document, formatted, replace: true);
        }
    }

    private async Task RunAsync(ConsolePageRun message)
    {
        if (!TryStart(message.Tab, out var tab, out var connection))
        {
            return;
        }

        try
        {
            var editorText = tab.Document.Text;
            var target = StatementLocator.ForRun(
                editorText, connection.Kind, message.SelectionStart, message.SelectionEnd, message.Cursor, message.CurrentOnly);
            if (target is null)
            {
                Log(tab.Id, false, Loc.Get("Console", "LogNothingToRun"));
                Send(new ConsoleHostShow(null, tab.Id, "messages"));
                return;
            }

            var parameters = await AskParametersAsync(tab.Id, target.Text, connection.Kind);
            if (parameters is null || _disposed)
            {
                return;
            }

            BeginResults(tab.Id);
            if (HasTransaction || (IsManual && _console.IsWrite(target.Text, connection.Kind)))
            {
                _transactionTabs.Add(tab.Id);
            }

            using var cancellation = StartRunning();
            var result = await _console.ExecuteAsync(
                new ConsoleRequest
                {
                    ConnectionId = connection.Id,
                    Sql = target.Text,
                    Parameters = parameters,
                    RevealedColumns = Revealed(tab.Id, connection.Id),
                    Manual = IsManual,
                },
                cancellation.Token);
            if (_disposed)
            {
                return;
            }

            LogTransactionNote(tab.Id, result.Transaction);
            if (result.IsSuccess && result.Execution is { } execution)
            {
                await ShowExecutionAsync(tab.Id, connection, target, parameters, execution, cancellation.Token);
                if (result is { InTransaction: true, IsWrite: true } && result.Transaction != ConsoleTransactionNote.Ended && !_disposed)
                {
                    Log(tab.Id, false, Loc.Get("Console", "LogTxPending"));
                }
            }
            else
            {
                ShowFailure(tab.Id, connection.Kind, editorText, target, result, markError: true);
            }
        }
        finally
        {
            StopRunning();
        }
    }

    private async Task ExplainAsync(ConsolePageExplain message)
    {
        if (!TryStart(message.Tab, out var tab, out var connection))
        {
            return;
        }

        try
        {
            var editorText = tab.Document.Text;
            var target = StatementLocator.ForRun(
                editorText, connection.Kind, message.SelectionStart, message.SelectionEnd, message.Cursor, currentOnly: true);
            if (target is null)
            {
                Log(tab.Id, false, Loc.Get("Console", "LogNothingToRun"));
                Send(new ConsoleHostShow(null, tab.Id, "messages"));
                return;
            }

            Send(new ConsoleHostMarkerClear(null, tab.Id));
            using var cancellation = StartRunning();
            var result = await _console.ExplainAsync(connection.Id, target.Text, cancellation.Token);
            if (_disposed)
            {
                return;
            }

            if (result.IsSuccess && result.Plan is { } plan)
            {
                var set = new ConsoleResultSet
                {
                    Id = ConsoleBridge.PlanResult,
                    Title = Loc.Get("Console", "PlanTitle"),
                    Data = plan,
                    StatementText = target.Text,
                    ConnectionId = connection.Id,
                    Kind = connection.Kind,
                };
                Store(tab.Id, set);
                await SendResultAsync(tab.Id, set);
                Log(tab.Id, false, Loc.Get("Console", "LogPlanDone"));
                Send(new ConsoleHostShow(null, tab.Id, ConsoleBridge.PlanResult));
            }
            else
            {
                ShowFailure(tab.Id, connection.Kind, editorText, target, result, markError: true);
            }
        }
        finally
        {
            StopRunning();
        }
    }

    private async Task ResultActionAsync(ConsolePageResultAction action)
    {
        if (FindResult(action.Tab, action.Result) is not { } set)
        {
            return;
        }

        switch (action.Action)
        {
            case "more":
                await FetchMoreAsync(action.Tab, set);
                break;

            case "csv":
            case "json":
                await ExportAsync(action.Tab, set, action.Action == "csv");
                break;

            case "copy":
                CopyRows(action.Tab, action.Result, 0, Math.Max(0, set.Data.Rows.Count - 1));
                break;
        }
    }

    /// <summary>Puts the parts of "Revisar e salvar" back together, then checks and saves them.</summary>
    private void OnEditSave(ConsolePageEditSave part)
    {
        var key = (part.Tab, part.Result, part.Token, part.Parts);
        if (part.Part == 0)
        {
            _editChanges.Clear();
            _editKey = key;
            _editNext = 0;
        }
        else if (_editKey != key || part.Part != _editNext)
        {
            _editChanges.Clear();
            _editKey = null;
            return;
        }

        _editChanges.AddRange(part.Changes);
        _editNext++;
        if (_editNext < part.Parts)
        {
            return;
        }

        var changes = _editChanges.ToArray();
        _editChanges.Clear();
        _editKey = null;
        _ = SaveEditsAsync(part.Tab, part.Result, part.Token, changes);
    }

    /// <summary>
    /// Checks the changes against the result held here (keys come from it, never from the page), shows the SQL for review,
    /// saves through <see cref="ConsoleService.SaveEditsAsync"/> and reads the rows again. A refused value or a failed row is
    /// marked in the grid; nothing is saved then.
    /// </summary>
    private async Task SaveEditsAsync(string tabId, string resultId, string token, IReadOnlyList<ConsoleRowChange> changes)
    {
        if (IsRunning || _disposed || Find(tabId) is null || FindResult(tabId, resultId) is not { } set)
        {
            return;
        }

        if (set.Edit is not { CanEdit: true } plan || !string.Equals(token, set.EditToken, StringComparison.Ordinal))
        {
            Log(tabId, true, Loc.Get("Console", "LogEditStale"));
            Send(new ConsoleHostShow(null, tabId, "messages"));
            return;
        }

        var build = ConsoleEditSql.Build(plan, set.Data, changes, Formatting.Culture);
        if (!build.IsValid || build.Batch is not { } batch)
        {
            foreach (var error in build.Errors)
            {
                Send(new ConsoleHostEditInvalid(null, tabId, resultId, error.Change, error.Column, Loc.Get("Console", "EditError_" + error.Kind)));
            }

            Log(tabId, true, Loc.Format("Console", build.Errors.Count == 1 ? "LogEditInvalidOne" : "LogEditInvalidMany", build.Errors.Count));
            return;
        }

        if (batch.Statements.Count == 0 || Dialogs is null)
        {
            return;
        }

        IsRunning = true;
        try
        {
            if (!await Dialogs.ReviewEditsAsync(batch) || _disposed)
            {
                return;
            }

            using var cancellation = StartRunning();
            if (IsManual)
            {
                _transactionTabs.Add(tabId);
            }

            var result = await _console.SaveEditsAsync(plan, batch, cancellation.Token, IsManual);
            if (_disposed)
            {
                return;
            }

            LogTransactionNote(tabId, result.Transaction);
            if (!result.IsSuccess)
            {
                ShowSaveFailure(tabId, resultId, result);
                return;
            }

            Log(tabId, false, Loc.Format("Console", result.InTransaction ? "LogTxEditSaved" : "LogEditSaved", batch.Updates, batch.Inserts, batch.Deletes));
            Send(new ConsoleHostEditSaved(null, tabId, resultId));

            // Read again, so values the database filled (identity, defaults, triggers) and the query's own order show.
            await ReloadAsync(tabId, set, set.Data.Rows.Count + batch.Inserts, cancellation.Token);
        }
        finally
        {
            StopRunning();
        }
    }

    private void ShowSaveFailure(string tabId, string resultId, ConsoleSaveResult result)
    {
        var text = result.Reason switch
        {
            _ when RefusalText(result.Transaction) is { } refusal => refusal,
            BlockReason.ApprovalDenied => Loc.Get("Console", "LogNotConfirmed"),
            BlockReason.CancelledByUser => Loc.Get("Console", result.InTransaction ? "LogTxCancelled" : "LogCancelled"),
            _ when result.FailedRows is { } rows => rows > 1
                ? Loc.Format("Console", "LogEditManyRows", rows)
                : Loc.Get("Console", "LogEditNoRow"),
            BlockReason.DatabaseError when !string.IsNullOrEmpty(result.Detail) => result.Detail,
            { } reason => Loc.Enum(reason),
            null => Loc.Enum(BlockReason.DatabaseError),
        };
        if (result.FailedChange is { } change)
        {
            Send(new ConsoleHostEditInvalid(null, tabId, resultId, change, -1, text));
        }

        Log(tabId, result.Reason != BlockReason.CancelledByUser, text);
        if (result.Reason != BlockReason.ApprovalDenied)
        {
            if (!result.InTransaction)
            {
                Log(tabId, false, Loc.Get("Console", "LogEditRolledBack"));
            }
            else if (result.Transaction != ConsoleTransactionNote.Ended)
            {
                Log(tabId, false, Loc.Get("Console", "LogTxRunUndone"));
            }
        }

        Send(new ConsoleHostShow(null, tabId, "messages"));
    }

    /// <summary>"Revelar": asks, records the reveal, then reads the result again with the column shown.</summary>
    private async Task RevealAsync(ConsolePageReveal message)
    {
        if (IsRunning || _disposed || FindResult(message.Tab, message.Result) is not { } set
            || set.Id == ConsoleBridge.PlanResult || message.Column >= set.Data.Columns.Count)
        {
            return;
        }

        var name = set.Data.Columns[message.Column].Name;
        if (!set.Data.MaskedColumns.Contains(name, StringComparer.OrdinalIgnoreCase) || Dialogs is null)
        {
            return;
        }

        IsRunning = true;
        try
        {
            if (!await Dialogs.ConfirmRevealAsync(name) || _disposed)
            {
                return;
            }

            if (!_console.RecordReveal(set.ConnectionId, name))
            {
                Log(message.Tab, true, Loc.Enum(BlockReason.VaultLocked));
                return;
            }

            RevealedSet(message.Tab, set.ConnectionId).Add(name);
            Log(message.Tab, false, Loc.Format("Console", "LogRevealed", name));
            using var cancellation = StartRunning();
            await ReloadAsync(message.Tab, set, set.Data.Rows.Count, cancellation.Token);
        }
        finally
        {
            StopRunning();
        }
    }

    /// <summary>
    /// Runs the set's statement again (same parameters, the columns revealed in the tab, at least as many rows as it showed)
    /// and replaces it on the page, edit description included.
    /// </summary>
    private async Task ReloadAsync(string tabId, ConsoleResultSet set, int rows, CancellationToken token)
    {
        var page = Math.Max(1, _settings.Load().ConsoleMaxRows);
        var result = await _console.ExecuteAsync(
            new ConsoleRequest
            {
                ConnectionId = set.ConnectionId,
                Sql = set.StatementText,
                Parameters = set.Parameters,
                MaxRows = Math.Clamp(Math.Max(rows, page), 1, ConsoleService.MaxRowsCeiling),
                RevealedColumns = Revealed(tabId, set.ConnectionId),
                Manual = IsManual,
            },
            token);
        if (_disposed)
        {
            return;
        }

        if (result.IsSuccess && result.Execution?.Statements.FirstOrDefault()?.Result is { } data && result.Execution.Statements.Count == 1)
        {
            set.Data = data;
            set.CanFetchMore = !result.IsWrite && data.Truncated && data.Rows.Count < ConsoleService.MaxRowsCeiling;
            await SendResultAsync(tabId, set);
            await SendEditAsync(tabId, set, token);
            Send(new ConsoleHostShow(null, tabId, set.Id));
        }
        else
        {
            ShowFailure(tabId, set.Kind, set.StatementText, new RunTarget(set.StatementText, 0), result, markError: false);
        }
    }

    /// <summary>
    /// Tells the page whether the grid may edit <paramref name="set"/>: the statement must read one table (the analyzer's
    /// reader), then <see cref="ConsoleService.PrepareEditAsync"/> checks the key, the types and the masks.
    /// </summary>
    private async Task SendEditAsync(string tabId, ConsoleResultSet set, CancellationToken token)
    {
        set.Edit = null;
        set.EditToken = "e" + (++_nextToken).ToString(System.Globalization.CultureInfo.InvariantCulture);
        ConsoleEditPlan? plan = null;
        string reason;
        if (set.Data.Columns.Count == 0 || set.Data.Columns.Count > ConsoleBridge.MaxEditColumns)
        {
            reason = Loc.Get("Console", "EditTooWide");
        }
        else
        {
            var shape = SelectSourceReader.Read(set.StatementText, set.Kind);
            if (!shape.IsSingleTable || shape.Table is null)
            {
                reason = Loc.Get("Console", "EditShape_" + shape.Refusal);
            }
            else
            {
                plan = await _console.PrepareEditAsync(set.ConnectionId, ToEditSource(shape), set.Data, token);
                reason = plan.CanEdit ? "" : Loc.Format("Console", "EditRefusal_" + plan.Refusal, plan.RefusalColumn ?? "");
            }
        }

        if (_disposed || FindResult(tabId, set.Id) != set)
        {
            return;
        }

        set.Edit = plan;
        var codes = plan is not null && plan.Columns.Count == set.Data.Columns.Count
            ? plan.Columns.Select(EditCode).ToArray()
            : [];
        var editable = plan?.CanEdit == true && codes.Length > 0;
        Send(new ConsoleHostResultEdit(
            null, tabId, set.Id, set.EditToken, editable, reason, plan?.CanCopyInsert == true, codes, editable ? plan!.Key : []));
    }

    private static ConsoleEditSource ToEditSource(SelectSource shape) => new(
        shape.Table!,
        shape.Items
            .Select(item => item.Kind switch
            {
                SelectItemKind.Star => ConsoleEditSourceItem.Star,
                SelectItemKind.Column => new ConsoleEditSourceItem(false, item.Column, item.Quoted, item.Alias),
                _ => ConsoleEditSourceItem.Expression with { Alias = item.Alias },
            })
            .ToArray());

    /// <summary>The page's code of a column: its value kind when editable, otherwise why it is locked.</summary>
    private static string EditCode(ConsoleEditColumn column) => column.Lock switch
    {
        ConsoleColumnLock.None => column.ValueKind.ToString().ToLowerInvariant(),
        ConsoleColumnLock.UnsupportedType => "unsupported",
        var other => other.ToString().ToLowerInvariant(),
    };

    /// <summary>"Copiar como INSERT" for the rows given: literal values, the result's plain table columns.</summary>
    private void CopyAsInsert(ConsolePageCopyInsert message)
    {
        if (FindResult(message.Tab, message.Result) is not { Edit: { CanCopyInsert: true } plan } set)
        {
            return;
        }

        var text = ConsoleEditSql.CopyAsInsert(plan, set.Data, message.From, message.To);
        if (text.Length > 0)
        {
            SetClipboard(text);
        }
    }

    /// <summary>The columns revealed in a tab for a connection (each reveal was confirmed and recorded).</summary>
    private HashSet<string> RevealedSet(string tabId, Guid connectionId)
    {
        if (!_revealed.TryGetValue((tabId, connectionId), out var names))
        {
            names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _revealed[(tabId, connectionId)] = names;
        }

        return names;
    }

    private IReadOnlyCollection<string> Revealed(string tabId, Guid connectionId) =>
        _revealed.TryGetValue((tabId, connectionId), out var names) ? names.ToArray() : [];

    /// <summary>"Buscar mais": the same read again with the row limit raised by one more page of the Console setting.</summary>
    private async Task FetchMoreAsync(string tabId, ConsoleResultSet set)
    {
        if (!set.CanFetchMore || IsRunning || Find(tabId) is null)
        {
            return;
        }

        IsRunning = true;
        try
        {
            var page = Math.Max(1, _settings.Load().ConsoleMaxRows);
            using var cancellation = StartRunning();
            var result = await _console.ExecuteAsync(
                new ConsoleRequest
                {
                    ConnectionId = set.ConnectionId,
                    Sql = set.StatementText,
                    Parameters = set.Parameters,
                    MaxRows = (int)Math.Min(ConsoleService.MaxRowsCeiling, (long)set.Data.Rows.Count + page),
                    RevealedColumns = Revealed(tabId, set.ConnectionId),
                    Manual = IsManual,
                },
                cancellation.Token);
            if (_disposed)
            {
                return;
            }

            if (result.IsSuccess && result.Execution?.Statements.FirstOrDefault()?.Result is { } data)
            {
                set.Data = data;
                set.CanFetchMore = data.Truncated && data.Rows.Count < ConsoleService.MaxRowsCeiling;
                await SendResultAsync(tabId, set);
                await SendEditAsync(tabId, set, cancellation.Token);
                Log(tabId, false, Loc.Format("Console", "LogFetched", set.Title, data.Rows.Count));
            }
            else
            {
                ShowFailure(tabId, set.Kind, set.StatementText, new RunTarget(set.StatementText, 0), result, markError: false);
            }
        }
        finally
        {
            StopRunning();
        }
    }

    private async Task ExportAsync(string tabId, ConsoleResultSet set, bool csv)
    {
        var extension = csv ? ".csv" : ".json";
        var path = await ConsoleFiles.PickExportAsync(Loc.Format("Console", "ExportFileName", set.Title), extension);
        if (path is null)
        {
            return;
        }

        try
        {
            var data = set.Data;
            var text = await Task.Run(() => csv ? ConsoleExport.ToCsv(data, Formatting.Culture) : ConsoleExport.ToJson(data));
            await ConsoleFiles.WriteExportAsync(path, text, withBom: csv);
            Log(tabId, false, Loc.Format("Console", "LogExported", Path.GetFileName(path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Console export not written ({ExceptionType}).", ex.GetType().Name);
            Log(tabId, true, Loc.Get("Console", "LogExportFailed"));
            Send(new ConsoleHostShow(null, tabId, "messages"));
        }
    }

    private void CopyRows(string tabId, string resultId, int from, int to)
    {
        if (FindResult(tabId, resultId) is not { } set)
        {
            return;
        }

        SetClipboard(ConsoleExport.ToText(set.Data, from, to, Formatting.Culture));
    }

    private void SetClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            // Another program holds the clipboard: nothing copied.
            _logger.LogWarning("Clipboard unavailable ({ExceptionType}).", ex.GetType().Name);
        }
    }

    /// <summary>Asks values for the parameters of <paramref name="sql"/>; an empty set when it has none, null when cancelled.</summary>
    private async Task<IReadOnlyDictionary<string, object?>?> AskParametersAsync(string tabId, string sql, DatabaseKind kind)
    {
        var names = SqlParameterScanner.FindPrompted(sql, kind);
        if (names.Count == 0)
        {
            return new Dictionary<string, object?>();
        }

        if (names.FirstOrDefault(name => !SqlParameterScanner.IsBindableName(name)) is { } bad)
        {
            Log(tabId, true, Loc.Format("Console", "LogBadParameter", bad));
            Send(new ConsoleHostShow(null, tabId, "messages"));
            return null;
        }

        return Dialogs is null
            ? null
            : await Dialogs.AskParametersAsync(names, _workspace.ParameterValues);
    }

    private async Task ShowExecutionAsync(
        string tabId,
        ConsoleConnectionItem connection,
        RunTarget target,
        IReadOnlyDictionary<string, object?> parameters,
        ExecutionResult execution,
        CancellationToken token)
    {
        var spans = StatementLocator.Split(target.Text, connection.Kind);
        string? first = null;
        for (var i = 0; i < execution.Statements.Count; i++)
        {
            var statement = execution.Statements[i];
            var number = i + 1;
            var elapsed = Formatting.Duration(statement.ElapsedMs);
            if (statement.Result is { } data)
            {
                var text = i < spans.Count && execution.Statements.Count == spans.Count
                    ? target.Text.Substring(spans[i].Start, spans[i].Length)
                    : target.Text;
                var set = new ConsoleResultSet
                {
                    Id = "r" + ++_nextResult,
                    Title = Loc.Format("Console", "ResultTitle", number),
                    Data = data,
                    StatementText = text,
                    ConnectionId = connection.Id,
                    Kind = connection.Kind,
                    Parameters = parameters,
                    CanFetchMore = data.Truncated && execution.Statements.Count == spans.Count && !_console.IsWrite(text, connection.Kind),
                };
                Store(tabId, set);
                await SendResultAsync(tabId, set);
                first ??= set.Id;
                if (!token.IsCancellationRequested && !_console.IsWrite(text, connection.Kind))
                {
                    await SendEditAsync(tabId, set, token);
                }

                Log(tabId, false, data.Truncated
                    ? Loc.Format("Console", "LogRowsLimited", number, data.Rows.Count, elapsed)
                    : Loc.Format("Console", data.Rows.Count == 1 ? "LogRowsOne" : "LogRowsMany", number, data.Rows.Count, elapsed));
            }
            else if (statement.AffectedRows is { } affected)
            {
                Log(tabId, false, Loc.Format("Console", affected == 1 ? "LogAffectedOne" : "LogAffectedMany", number, affected, elapsed));
            }
            else
            {
                Log(tabId, false, Loc.Format("Console", "LogDone", number, elapsed));
            }
        }

        if (execution.Committed)
        {
            Log(tabId, false, Loc.Get("Console", "LogCommitted"));
        }

        Send(new ConsoleHostShow(null, tabId, first ?? "messages"));
    }

    /// <summary>Writes what went wrong in Mensagens and, for a database error, marks its line in the editor.</summary>
    private void ShowFailure(string tabId, DatabaseKind kind, string editorText, RunTarget target, ConsoleResult result, bool markError)
    {
        var text = result.Reason switch
        {
            _ when RefusalText(result.Transaction) is { } refusal => refusal,
            BlockReason.StatementNotAllowed when result.Detail == nameof(StatementKind.TransactionControl) => Loc.Get("Console", "LogTxUseButtons"),
            BlockReason.DdlMustBeAlone => Loc.Get("Console", "LogTxDdlAlone"),
            BlockReason.CancelledByUser => Loc.Get("Console", result.InTransaction ? "LogTxCancelled" : "LogCancelled"),
            BlockReason.ApprovalDenied => Loc.Get("Console", "LogNotConfirmed"),
            BlockReason.DatabaseError when !string.IsNullOrEmpty(result.Detail) => result.Detail,
            { } reason => Loc.Enum(reason),
            null => Loc.Enum(BlockReason.DatabaseError),
        };
        Log(tabId, result.Reason != BlockReason.CancelledByUser, text);
        if (result.InTransaction && result.Transaction != ConsoleTransactionNote.Ended)
        {
            Log(tabId, false, Loc.Get("Console", "LogTxRunUndone"));
        }

        if (markError && result.Reason == BlockReason.DatabaseError)
        {
            var place = StatementLocator.LocateError(
                editorText, target, kind, result.ErrorStatement, result.ErrorLine, result.ErrorPosition);
            Send(new ConsoleHostMarker(null, tabId, place.Line, place.Column, text));
        }

        Send(new ConsoleHostShow(null, tabId, "messages"));
    }

    /// <summary>Checks a run can start and marks it as running (Run off, Cancel on) before any dialog.</summary>
    private bool TryStart(string tabId, out ConsoleTabItem tab, out ConsoleConnectionItem connection)
    {
        tab = Find(tabId)!;
        connection = SelectedConnection!;
        if (IsRunning || IsLeaving || _disposed || tab is null)
        {
            return false;
        }

        if (connection is null)
        {
            Log(tabId, true, Loc.Get("Console", "LogNoConnection"));
            Send(new ConsoleHostShow(null, tabId, "messages"));
            return false;
        }

        IsRunning = true;
        return true;
    }

    private CancellationTokenSource StartRunning()
    {
        var cancellation = new CancellationTokenSource();
        _running = cancellation;
        Send(new ConsoleHostState(null, true));
        return cancellation;
    }

    private void StopRunning()
    {
        _running = null;
        IsRunning = false;
        if (!_disposed)
        {
            Send(new ConsoleHostState(null, false));
        }
    }

    private void BeginResults(string tabId)
    {
        _results.Remove(tabId);
        Send(new ConsoleHostResultsClear(null, tabId));
        Send(new ConsoleHostMarkerClear(null, tabId));
    }

    private void Store(string tabId, ConsoleResultSet set)
    {
        if (!_results.TryGetValue(tabId, out var sets))
        {
            sets = [];
            _results[tabId] = sets;
        }

        sets.RemoveAll(existing => existing.Id == set.Id);
        sets.Add(set);
    }

    private ConsoleResultSet? FindResult(string tabId, string resultId) =>
        _results.TryGetValue(tabId, out var sets) ? sets.FirstOrDefault(set => set.Id == resultId) : null;

    /// <summary>Streams a result set to the page, serialized off the UI thread and posted a few messages per turn.</summary>
    private async Task SendResultAsync(string tabId, ConsoleResultSet set)
    {
        var data = set.Data;
        var messages = await Task.Run(() => ConsoleBridge
            .SerializeResult(tabId, set.Id, set.Title, data, set.CanFetchMore, value => ConsoleExport.Display(value, Formatting.Culture))
            .ToList());
        for (var i = 0; i < messages.Count && !_disposed; i++)
        {
            MessageForPage?.Invoke(this, messages[i]);
            if ((i + 1) % MessagesPerTurn == 0)
            {
                await Task.Yield();
            }
        }
    }

    private void Log(string tabId, bool isError, string text) =>
        Send(new ConsoleHostLog(null, tabId, isError, DateTime.Now.ToString("HH:mm:ss", Formatting.Culture), text));

    private void AddTab(ConsoleDocument document)
    {
        var tab = new ConsoleTabItem(document);
        Tabs.Add(tab);
        SendText(document, replace: false);
        SelectedTab = tab;
        _workspace.Save();
    }

    private void RemoveTab(ConsoleTabItem tab)
    {
        var index = Tabs.IndexOf(tab);
        Tabs.Remove(tab);
        _workspace.Documents.Remove(tab.Document);
        _results.Remove(tab.Id);
        _transactionTabs.Remove(tab.Id);
        _textIds.Remove(tab.Id);
        foreach (var key in _revealed.Keys.Where(key => key.Tab == tab.Id).ToArray())
        {
            _revealed.Remove(key);
        }
        if (_pageReady)
        {
            Send(new ConsoleHostTabClose(null, tab.Id));
        }

        if (SelectedTab is null || SelectedTab == tab)
        {
            SelectedTab = Tabs[Math.Clamp(index, 0, Tabs.Count - 1)];
        }

        _workspace.Save();
    }

    private ConsoleTabItem? Find(string tabId) => Tabs.FirstOrDefault(tab => tab.Id == tabId);

    private void SendText(ConsoleDocument document, bool replace) => SendText(document, document.Text, replace);

    private void SendText(ConsoleDocument document, string text, bool replace)
    {
        if (!_pageReady)
        {
            return;
        }

        _textIds.Remove(document.Id);
        foreach (var json in ConsoleBridge.SerializeText(document.Id, text, replace))
        {
            MessageForPage?.Invoke(this, json);
        }
    }

    private Task ShowMessageAsync(string titleKey, string textKey) =>
        Dialogs?.ShowMessageAsync(Loc.Get("Console", titleKey), Loc.Get("Console", textKey)) ?? Task.CompletedTask;

    private void SendConnection()
    {
        if (_pageReady)
        {
            Send(new ConsoleHostConnection(null, SelectedConnection?.ToView()));
        }
    }

    private void Send(ConsoleHostMessage message) => MessageForPage?.Invoke(this, ConsoleBridge.Serialize(message));

    private void OnConnectionsChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(Reload);

    /// <summary>Every saved connection, enabled or not: the Console is the owner's, not bound by the AI switches.</summary>
    private void Reload()
    {
        var selectedId = SelectedConnection?.Id ?? _workspace.ConnectionId;
        var items = _connections.GetAll().Select(profile => new ConsoleConnectionItem(profile)).ToArray();

        // Clearing the list empties the picker for a moment: that is not the owner changing connection.
        _reloading = true;
        try
        {
            Connections.Clear();
            foreach (var item in items)
            {
                Connections.Add(item);
            }

            HasConnections = items.Length > 0;
            SelectedConnection = items.FirstOrDefault(item => item.Id == selectedId) ?? items.FirstOrDefault();
        }
        finally
        {
            _reloading = false;
        }

        if (_console.Transaction is { } open && items.All(item => item.Id != open.ConnectionId))
        {
            // Its connection was deleted: there is nothing left to show it under.
            _ = _console.AbandonTransactionAsync(ConsoleTransactionCause.ConnectionChange);
        }
    }
}

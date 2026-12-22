using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Gateway;
using Doorman.SqlAnalysis.Completion;
using Microsoft.UI.Dispatching;

namespace Doorman.App.ViewModels;

/// <summary>
/// Suggestions while typing and marks for what is wrong (phase 4.4). <see cref="ConsoleCatalog"/> keeps the names of the
/// connection's database and does the work outside the UI thread; this model asks it about the tab shown and hands the answers
/// to the page. Neither ever holds back a run.
/// </summary>
public sealed partial class ConsoleViewModel
{
    /// <summary>Added to the page's own delay: a suggestion sends the text at every letter, which is no reason to check it.</summary>
    private static readonly TimeSpan CheckDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>Id of the last text the page sent of each tab; none while the text is still the one the app sent.</summary>
    private readonly Dictionary<string, string?> _textIds = new(StringComparer.Ordinal);
    private DispatcherQueueTimer? _checkTimer;
    private CancellationTokenSource? _completing;
    private CancellationTokenSource? _checking;

    /// <summary>"Recarregar estrutura": reads the names of the connection's database again.</summary>
    [RelayCommand]
    private void ReloadNames()
    {
        if (SelectedConnection is { } connection)
        {
            _catalog.Reload(connection.Id);
        }
    }

    private void StartCompletion()
    {
        _checkTimer = _dispatcher.CreateTimer();
        _checkTimer.Interval = CheckDelay;
        _checkTimer.IsRepeating = false;
        _checkTimer.Tick += (_, _) => _ = CheckAsync();
        _catalog.Changed += OnNamesChanged;
    }

    private void StopCompletion()
    {
        _catalog.Changed -= OnNamesChanged;
        _checkTimer?.Stop();
        _completing?.Cancel();
        _checking?.Cancel();
    }

    /// <summary>
    /// Starts loading the names of the connection picked. Only once the editor is there: until then the picker may show a
    /// connection that is not the owner's choice yet.
    /// </summary>
    private void PrepareNames()
    {
        if (!_pageReady || !_initialized)
        {
            return;
        }

        _completing?.Cancel();
        _checking?.Cancel();
        if (SelectedConnection is { } connection)
        {
            _catalog.Prepare(connection.Id);
            ScheduleCheck();
        }
    }

    /// <summary>Checks the tab shown after a pause.</summary>
    private void ScheduleCheck()
    {
        if (_pageReady && !_disposed)
        {
            _checkTimer?.Stop();
            _checkTimer?.Start();
        }
    }

    private async Task CompleteAsync(ConsolePageComplete request)
    {
        _completing?.Cancel();
        var result = SqlCompletionResult.None;
        if (Find(request.Tab) is { } tab && SelectedConnection is { } connection && !_disposed)
        {
            using var completing = new CancellationTokenSource();
            _completing = completing;
            try
            {
                result = await _catalog.CompleteAsync(
                    connection.Id, tab.Document.Text, request.Offset, request.Automatic, completing.Token);
            }
            catch (OperationCanceledException)
            {
                // The page asked something newer, or the connection changed: it no longer waits for this one.
            }
            finally
            {
                if (_completing == completing)
                {
                    _completing = null;
                }
            }
        }

        if (!_disposed)
        {
            Send(ConsoleBridge.FitCompletions(request.Id!, result));
        }
    }

    private async Task CheckAsync()
    {
        _checkTimer?.Stop();
        _checking?.Cancel();
        if (_disposed || SelectedTab is not { } tab || SelectedConnection is not { } connection)
        {
            return;
        }

        var id = _textIds.GetValueOrDefault(tab.Id);
        using var checking = new CancellationTokenSource();
        _checking = checking;
        try
        {
            var problems = await _catalog.CheckAsync(connection.Id, tab.Document.Text, checking.Token);
            if (!_disposed && !checking.IsCancellationRequested)
            {
                Send(ConsoleBridge.FitProblems(id, tab.Id, problems.Select(problem => new ConsoleProblemView(
                    problem.Start,
                    problem.End,
                    problem.Kind == SqlProblemKind.UnknownTable,
                    Loc.Format("Console", "Problem_" + problem.Kind, problem.Name ?? "")))));
            }
        }
        catch (OperationCanceledException)
        {
            // Something newer is checked.
        }
        finally
        {
            if (_checking == checking)
            {
                _checking = null;
            }
        }
    }

    /// <summary>More names to check with; and one short line when the owner asked for them or they could not be read.</summary>
    private void OnNamesChanged(object? sender, ConsoleCatalogChange change) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed || change.ConnectionId != SelectedConnection?.Id)
        {
            return;
        }

        ScheduleCheck();
        var note = change.State switch
        {
            ConsoleCatalogState.Failed => "LogNamesFailed",
            ConsoleCatalogState.Loaded when change.Asked => "LogNamesLoaded",
            _ => null,
        };
        if (note is not null && _pageReady && SelectedTab is { } tab)
        {
            Log(tab.Id, false, Loc.Get("Console", note));
        }
    });
}

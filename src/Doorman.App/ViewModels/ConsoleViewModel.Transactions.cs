using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Gateway;
using Microsoft.UI.Dispatching;

namespace Doorman.App.ViewModels;

/// <summary>
/// Transaction mode of the Console (phase 4.3): Automático or Manual, Commit and Rollback, how long the transaction has been
/// open, and what Mensagens says about it. <see cref="ConsoleService"/> owns the transaction and asks before it is left; this
/// model puts the picker back while the owner decides. A new page starts in Automático.
/// </summary>
public sealed partial class ConsoleViewModel
{
    private const int AutomaticMode = 0;
    private const int ManualMode = 1;

    /// <summary>Tabs that ran something in the open transaction: closing one asks, and they are told how it ended.</summary>
    private readonly HashSet<string> _transactionTabs = new(StringComparer.Ordinal);
    private DispatcherQueueTimer? _transactionClock;

    /// <summary>Position of the mode picker: 0 Automático, 1 Manual (-1 for a moment while the picker loads).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManual))]
    public partial int ModeIndex { get; set; }

    /// <summary>Writes wait for Commit. Also true while a transaction is open, whatever the picker shows for a moment.</summary>
    public bool IsManual => ModeIndex == ManualMode || HasTransaction;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManual))]
    [NotifyPropertyChangedFor(nameof(CanEndTransaction))]
    [NotifyPropertyChangedFor(nameof(CanSwitchConnection))]
    public partial bool HasTransaction { get; set; }

    [ObservableProperty]
    public partial bool IsTransactionLong { get; set; }

    /// <summary>"Transação aberta há 02:05".</summary>
    [ObservableProperty]
    public partial string TransactionText { get; set; } = "";

    /// <summary>The owner is deciding what to do with the transaction.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    [NotifyPropertyChangedFor(nameof(CanEndTransaction))]
    [NotifyPropertyChangedFor(nameof(CanChangeMode))]
    [NotifyPropertyChangedFor(nameof(CanSwitchConnection))]
    public partial bool IsLeaving { get; set; }

    public bool CanEndTransaction => HasTransaction && !IsRunning && !IsLeaving;

    public bool CanChangeMode => !IsRunning && !IsLeaving;

    public bool CanSwitchConnection => HasConnections && !IsLeaving && !(IsRunning && IsManual);

    /// <summary>Asks about the open transaction before something that ends it. True when that may go on.</summary>
    internal async Task<bool> LeaveAsync(ConsoleTransactionCause cause)
    {
        if (IsLeaving)
        {
            return false;
        }

        IsLeaving = true;
        try
        {
            return await _console.LeaveAsync(cause);
        }
        finally
        {
            IsLeaving = false;
        }
    }

    [RelayCommand]
    private Task CommitAsync() => EndTransactionAsync(_console.CommitAsync);

    [RelayCommand]
    private Task RollbackAsync() => EndTransactionAsync(_console.RollbackAsync);

    /// <summary>Commit or rollback; how it went arrives in <see cref="OnTransactionEnded"/>, as for any other end.</summary>
    private async Task EndTransactionAsync(Func<Task> end)
    {
        if (!CanEndTransaction)
        {
            return;
        }

        using var running = StartRunning();
        IsRunning = true;
        try
        {
            await end();
        }
        finally
        {
            StopRunning();
        }
    }

    partial void OnModeIndexChanged(int value)
    {
        if (value == AutomaticMode && _console.Transaction is not null)
        {
            _ = BackToAutomaticAsync();
        }
    }

    /// <summary>Shows Manual again while the owner decides; Automático only once nothing is open.</summary>
    private async Task BackToAutomaticAsync()
    {
        // The picker is still handling the click: change it back afterwards.
        await Task.Yield();
        ModeIndex = ManualMode;
        if (await LeaveAsync(ConsoleTransactionCause.ModeChange) && !_disposed)
        {
            ModeIndex = AutomaticMode;
        }
    }

    /// <summary>Shows the transaction's connection again while the owner decides; the one picked only once nothing is open.</summary>
    private async Task SwitchConnectionAsync(Guid current, Guid wanted)
    {
        await Task.Yield();
        SelectedConnection = Connections.FirstOrDefault(item => item.Id == current);
        if (await LeaveAsync(ConsoleTransactionCause.ConnectionChange) && !_disposed)
        {
            SelectedConnection = Connections.FirstOrDefault(item => item.Id == wanted) ?? SelectedConnection;
        }
    }

    private void StartTransactions()
    {
        _transactionClock = _dispatcher.CreateTimer();
        _transactionClock.Interval = TimeSpan.FromSeconds(1);
        _transactionClock.Tick += (_, _) => ShowTransactionAge();
        _console.TransactionChanged += OnTransactionChanged;
        _console.TransactionEnded += OnTransactionEnded;
        RefreshTransaction();
    }

    /// <summary>The page is gone: without it nobody could commit, so whatever is open is rolled back.</summary>
    private void StopTransactions()
    {
        _transactionClock?.Stop();
        _console.TransactionChanged -= OnTransactionChanged;
        _console.TransactionEnded -= OnTransactionEnded;
        _ = _console.AbandonTransactionAsync(ConsoleTransactionCause.PageClose);
    }

    private void OnTransactionChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(RefreshTransaction);

    private void OnTransactionEnded(object? sender, ConsoleTransactionEnd end) => _dispatcher.TryEnqueue(() => ShowTransactionEnd(end));

    private void RefreshTransaction()
    {
        if (_disposed)
        {
            return;
        }

        var open = _console.Transaction;
        HasTransaction = open is not null;
        IsTransactionLong = open?.IsLong == true;
        ShowTransactionAge();
        if (open is not null)
        {
            _transactionClock?.Start();
        }
        else
        {
            _transactionClock?.Stop();
        }
    }

    private void ShowTransactionAge()
    {
        var age = _console.TransactionAge;
        TransactionText = HasTransaction
            ? Loc.Format("Console", "TxOpenFor", age.ToString(age.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss", Formatting.Culture))
            : "";
    }

    private void ShowTransactionEnd(ConsoleTransactionEnd end)
    {
        if (_disposed)
        {
            return;
        }

        var text = end switch
        {
            { Outcome: ConsoleTransactionOutcome.Committed, Cause: ConsoleTransactionCause.Ddl } => Loc.Get("Console", "LogTxCommittedForDdl"),
            { Outcome: ConsoleTransactionOutcome.Committed } => Loc.Get("Console", "LogTxCommitted"),
            { Outcome: ConsoleTransactionOutcome.RolledBack } => Loc.Get("Console", "LogTxRolledBack"),
            { Outcome: ConsoleTransactionOutcome.CommitRefused } => Loc.Format("Console", "LogTxCommitRefused", end.Detail ?? "").TrimEnd(),
            { Cause: ConsoleTransactionCause.Database } => Loc.Get("Console", "LogTxEnded"),
            _ => Loc.Get("Console", "LogTxCommitUnknown"),
        };
        var failed = end.Outcome is ConsoleTransactionOutcome.CommitRefused or ConsoleTransactionOutcome.Unknown;
        if (SelectedTab is { } selected)
        {
            _transactionTabs.Add(selected.Id);
        }

        foreach (var tab in _transactionTabs)
        {
            Log(tab, failed, text);
            Send(new ConsoleHostShow(null, tab, "messages"));
        }

        _transactionTabs.Clear();
    }

    /// <summary>Says what a run did to the transaction, before its own messages. The end of one is told by its event.</summary>
    private void LogTransactionNote(string tabId, ConsoleTransactionNote note)
    {
        switch (note)
        {
            case ConsoleTransactionNote.Opened:
                Log(tabId, false, Loc.Get("Console", _console.Transaction?.UsesWriteUser == true ? "LogTxOpenedWriteUser" : "LogTxOpened"));
                ScheduleCheck();
                break;

            case ConsoleTransactionNote.Restarted:
                Log(tabId, true, Loc.Get("Console", "LogTxRestarted"));
                break;
        }
    }

    /// <summary>Why a run was refused because of the transaction; null when it was not.</summary>
    private static string? RefusalText(ConsoleTransactionNote note) => note switch
    {
        ConsoleTransactionNote.OtherConnection => Loc.Get("Console", "LogTxOtherConnection"),
        ConsoleTransactionNote.Unsupported => Loc.Get("Console", "LogTxUnsupported"),
        ConsoleTransactionNote.StructureChanged => Loc.Get("Console", "LogTxStructureChanged"),
        _ => null,
    };
}

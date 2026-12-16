using System.Runtime.InteropServices;
using Doorman.App.ViewModels;
using Doorman.App.Views;
using Doorman.App.Views.Approvals;
using Doorman.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace Doorman.App.Services;

/// <summary>
/// Shows approval requests to the person. When the main window is in front, a ContentDialog asks for the answer
/// (one at a time, queued); otherwise a Windows notification does. A request answered, expired or cancelled
/// elsewhere closes its dialog. Created once at startup and started once the main window exists.
/// </summary>
internal sealed class ApprovalPresenter
{
    private readonly IApprovalBroker _broker;
    private readonly ApprovalDecisions _decisions;
    private readonly ApprovalNotifier _notifier;
    private readonly TimeProvider _time;
    private readonly Queue<ApprovalRequest> _queue = new();
    private DispatcherQueue? _dispatcher;
    private MainWindow? _window;
    private ApprovalDialog? _dialog;
    private Guid? _dialogRequestId;

    public ApprovalPresenter(IApprovalBroker broker, ApprovalDecisions decisions, ApprovalNotifier notifier, TimeProvider time)
    {
        _broker = broker;
        _decisions = decisions;
        _notifier = notifier;
        _time = time;
    }

    /// <summary>Starts listening. Call on the UI thread after the main window has been created.</summary>
    public void Start(MainWindow window)
    {
        _window = window;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _broker.Requested += OnRequested;
        _broker.PendingChanged += OnPendingChanged;
        _notifier.ApprovalBodyActivated += OnBodyActivated;
        _notifier.Start();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private void OnRequested(object? sender, ApprovalRequest request) => _dispatcher?.TryEnqueue(() => Route(request));

    private void OnPendingChanged(object? sender, EventArgs e) => _dispatcher?.TryEnqueue(CloseDialogIfResolved);

    private void OnBodyActivated(object? sender, Guid requestId)
    {
        var request = _broker.Pending.FirstOrDefault(candidate => candidate.Id == requestId);
        if (request is not null)
        {
            _queue.Enqueue(request);
            ShowNextDialog();
        }
    }

    private void Route(ApprovalRequest request)
    {
        if (!IsPending(request.Id))
        {
            return;
        }

        if (IsMainWindowInFront())
        {
            _queue.Enqueue(request);
            ShowNextDialog();
        }
        else
        {
            _notifier.ShowApproval(request);
        }
    }

    private void ShowNextDialog()
    {
        while (_dialog is null && _queue.Count > 0)
        {
            var request = _queue.Dequeue();
            if (IsPending(request.Id))
            {
                _ = ShowDialogAsync(request);
                return;
            }
        }
    }

    /// <summary>Asks the person. Sets <see cref="_dialog"/> before its first await, so the queue sees it as open.</summary>
    private async Task ShowDialogAsync(ApprovalRequest request)
    {
        var item = new ApprovalItemViewModel(request, decide: null, _decisions.GrantMinutesFor(request));
        var dialog = new ApprovalDialog(item, _window!.Content.XamlRoot, _time);
        _dialog = dialog;
        _dialogRequestId = request.Id;

        ContentDialogResult result;
        try
        {
            result = await dialog.ShowThemedAsync();
        }
        catch (InvalidOperationException)
        {
            // Another ContentDialog is already open: the request stays reachable through a notification.
            ClearDialog();
            if (IsPending(request.Id))
            {
                _notifier.ShowApproval(request);
            }

            ShowNextDialog();
            return;
        }

        ClearDialog();
        if (dialog.ApprovedSimilar)
        {
            _decisions.Decide(request.Id, approved: true, grantSimilar: true);
            ShowNextDialog();
            return;
        }

        switch (result)
        {
            case ContentDialogResult.Primary:
                _decisions.Decide(request.Id, approved: true);
                break;
            case ContentDialogResult.Secondary:
                _decisions.Decide(request.Id, approved: false);
                break;
            default:
                // Closed without an answer (Esc) or hidden because it was resolved elsewhere.
                if (IsPending(request.Id))
                {
                    _notifier.ShowApproval(request);
                }

                break;
        }

        ShowNextDialog();
    }

    private void CloseDialogIfResolved()
    {
        if (_dialog is not null && _dialogRequestId is { } id && !IsPending(id))
        {
            _dialog.Hide();
        }
    }

    private void ClearDialog()
    {
        _dialog = null;
        _dialogRequestId = null;
    }

    private bool IsPending(Guid requestId) => _broker.Pending.Any(request => request.Id == requestId);

    /// <summary>True when the main window is visible and is the foreground window of the desktop.</summary>
    private bool IsMainWindowInFront()
    {
        var window = _window!;
        return window.AppWindow.IsVisible && GetForegroundWindow() == WindowNative.GetWindowHandle(window);
    }
}

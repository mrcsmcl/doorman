using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views.Approvals;

/// <summary>
/// "Uma IA quer executar isto": shows a pending request and asks Aprovar or Negar, or, when the request can be
/// granted, "Aprovar e liberar parecidas" (a button in the content that closes the dialog with
/// <see cref="ApprovedSimilar"/> set). Closes itself when the countdown reaches zero. Esc or the close gesture gives
/// no answer; the presenter then keeps the request reachable.
/// </summary>
public sealed partial class ApprovalDialog : ContentDialog
{
    private readonly DispatcherQueueTimer _timer;
    private readonly TimeProvider _time;

    public ApprovalDialog(ApprovalItemViewModel item, XamlRoot root, TimeProvider time)
    {
        Item = item;
        _time = time;
        XamlRoot = root;
        InitializeComponent();

        Title = Loc.Get("Approvals", "DialogTitle");
        PrimaryButtonText = Loc.Get("Approvals", "ApproveButton");
        SecondaryButtonText = Loc.Get("Approvals", "DenyButton");
        PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"];
        DefaultButton = ContentDialogButton.None;

        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => Tick();
        Closed += (_, _) => _timer.Stop();

        Tick();
        _timer.Start();
    }

    public ApprovalItemViewModel Item { get; }

    /// <summary>"Aprovar e liberar parecidas" was pressed. The dialog then closes with <see cref="ContentDialogResult.None"/>.</summary>
    public bool ApprovedSimilar { get; private set; }

    private void OnApproveSimilarClick(object sender, RoutedEventArgs e)
    {
        ApprovedSimilar = true;
        Hide();
    }

    private void Tick()
    {
        var now = _time.GetUtcNow();
        Item.Refresh(now);
        if (Item.HasExpired(now))
        {
            _timer.Stop();
            Hide();
        }
    }
}

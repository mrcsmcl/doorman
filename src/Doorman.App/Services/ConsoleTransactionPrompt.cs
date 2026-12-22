using Doorman.Gateway;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Services;

/// <summary>
/// Asks the owner, in a dialog over the main window, what to do with the Console's open transaction before something that
/// cannot keep it. No window, or a dialog that cannot open, counts as Cancelar, except where only a limited time is given to
/// answer (locking, updating): there it is no answer, which means rollback.
/// </summary>
internal sealed class ConsoleTransactionPrompt : IConsoleTransactionPrompt
{
    public Task<ConsoleTransactionAnswer> AskAsync(ConsoleTransactionQuestion question, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(question);
        var text = Loc.Get("Console", "TxAskText");
        if (question.AnswerWithin is { } limit)
        {
            text += " " + Loc.Format("Console", "TxAskLimit", (int)limit.TotalSeconds);
        }

        return ShowAsync(
            // Asked for by the owner, maybe from the tray with the window minimized.
            bringToFront: question.CanCancel,
            root => new ContentDialog
            {
                XamlRoot = root,
                Title = Loc.Format("Console", "TxAskTitle", question.Transaction.ConnectionName),
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = Loc.Get("Console", "TxCommit"),
                SecondaryButtonText = Loc.Get("Console", "TxRollback"),
                CloseButtonText = question.CanCancel ? Loc.Get("Console", "TxCancel") : "",
                DefaultButton = question.CanCancel ? ContentDialogButton.Close : ContentDialogButton.None,
            },
            question.CanCancel,
            result => result switch
            {
                ContentDialogResult.Primary => ConsoleTransactionAnswer.Commit,
                ContentDialogResult.Secondary => ConsoleTransactionAnswer.Rollback,
                _ => question.CanCancel ? ConsoleTransactionAnswer.Cancel : ConsoleTransactionAnswer.None,
            },
            question.AnswerWithin is null ? ConsoleTransactionAnswer.Cancel : ConsoleTransactionAnswer.None,
            cancellationToken);
    }

    public Task<bool> ConfirmDdlCommitAsync(ConsoleTransactionInfo transaction, CancellationToken cancellationToken) =>
        ShowAsync(
            bringToFront: false,
            root => new ContentDialog
            {
                XamlRoot = root,
                Title = Loc.Get("Console", "TxDdlTitle"),
                Content = new TextBlock { Text = Loc.Get("Console", "TxDdlText"), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = Loc.Get("Console", "TxDdlConfirm"),
                CloseButtonText = Loc.Get("Console", "TxCancel"),
                DefaultButton = ContentDialogButton.Close,
            },
            canClose: true,
            result => result == ContentDialogResult.Primary,
            unavailable: false,
            cancellationToken);

    /// <summary>Shows the dialog on the UI thread; the token hides it. Without a close button, Esc does not close it either.</summary>
    private static Task<T> ShowAsync<T>(
        bool bringToFront,
        Func<XamlRoot, ContentDialog> build,
        bool canClose,
        Func<ContentDialogResult, T> read,
        T unavailable,
        CancellationToken cancellationToken)
    {
        if (App.Current.Window is not { } window)
        {
            return Task.FromResult(unavailable);
        }

        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        return window.DispatcherQueue.TryEnqueue(() => _ = RunAsync()) ? answer.Task : Task.FromResult(unavailable);

        async Task RunAsync()
        {
            try
            {
                if (window.Content?.XamlRoot is not { } root || cancellationToken.IsCancellationRequested)
                {
                    answer.TrySetResult(unavailable);
                    return;
                }

                if (bringToFront)
                {
                    App.Current.ShowWindow();
                }

                var dialog = build(root);
                if (!canClose)
                {
                    dialog.Closing += (_, args) =>
                        args.Cancel = args.Result == ContentDialogResult.None && !cancellationToken.IsCancellationRequested;
                }

                using var registration = cancellationToken.Register(() => window.DispatcherQueue.TryEnqueue(dialog.Hide));
                answer.TrySetResult(read(await dialog.ShowThemedAsync()));
            }
            catch (Exception)
            {
                // Another dialog is open, or the window is closing.
                answer.TrySetResult(unavailable);
            }
        }
    }
}

using Doorman.App.ViewModels;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Doorman.Gateway;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.Services;

/// <summary>
/// Asks the owner, in a dialog over the main window, before a Console write on a production connection runs. Shows the
/// connection with its environment and the SQL exactly as it will be sent. No window, or any failure, counts as "no".
/// </summary>
internal sealed class ConsoleWriteConfirmer : IConsoleWriteConfirmer
{
    public Task<bool> ConfirmWriteAsync(ConsoleWriteConfirmation confirmation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        if (App.Current.Window is not { } window)
        {
            return Task.FromResult(false);
        }

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!window.DispatcherQueue.TryEnqueue(() => _ = AskAsync(window, confirmation, answer, cancellationToken)))
        {
            return Task.FromResult(false);
        }

        return answer.Task;
    }

    private static async Task AskAsync(
        Window window, ConsoleWriteConfirmation confirmation, TaskCompletionSource<bool> answer, CancellationToken cancellationToken)
    {
        try
        {
            if (window.Content?.XamlRoot is not { } root || cancellationToken.IsCancellationRequested)
            {
                answer.TrySetResult(false);
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = root,
                Title = Loc.Get("Console", "ConfirmTitle"),
                Content = BuildContent(confirmation),
                PrimaryButtonText = Loc.Get("Console", "ConfirmRun"),
                CloseButtonText = Loc.Get("Console", "ConfirmCancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            using var registration = cancellationToken.Register(() => window.DispatcherQueue.TryEnqueue(dialog.Hide));
            var result = await dialog.ShowThemedAsync();
            answer.TrySetResult(result == ContentDialogResult.Primary && !cancellationToken.IsCancellationRequested);
        }
        catch (Exception)
        {
            // Another dialog already open, window closing...: nothing runs.
            answer.TrySetResult(false);
        }
    }

    private static StackPanel BuildContent(ConsoleWriteConfirmation confirmation)
    {
        var panel = new StackPanel { Width = 520, Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Get("Console", "ConfirmText"),
            TextWrapping = TextWrapping.Wrap,
        });

        var connection = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        connection.Children.Add(new TextBlock
        {
            Text = confirmation.ConnectionName,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        connection.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["StatusBadgeBorderStyle"],
            Background = UiBindings.EnvironmentBackground(confirmation.Environment),
            Child = new TextBlock
            {
                Text = Loc.Enum(confirmation.Environment),
                Foreground = UiBindings.EnvironmentForeground(confirmation.Environment),
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            },
        });
        connection.Children.Add(new TextBlock
        {
            Text = Formatting.OperationList(confirmation.Operations),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(connection);

        panel.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["MonospaceBlockStyle"],
            MaxHeight = 280,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = confirmation.Sql,
                    Style = (Style)Application.Current.Resources["MonospaceTextStyle"],
                    TextWrapping = TextWrapping.NoWrap,
                },
            },
        });
        return panel;
    }
}

using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.Core;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>"Nova consulta" / "Editar consulta": name, connection, SQL with its parameters and the approval switch.</summary>
public sealed partial class SavedQueryEditorDialog : ContentDialog
{
    public SavedQueryEditorDialog(
        string title,
        string actionText,
        IReadOnlyList<ConnectionProfile> connections,
        SavedQuery? existing,
        IReadOnlyCollection<string> takenNames)
    {
        ViewModel = new SavedQueryEditorViewModel(connections, existing, takenNames);
        InitializeComponent();
        Title = title;
        PrimaryButtonText = actionText;
        CloseButtonText = Loc.Get("SavedQueries", "CancelButton");
    }

    public SavedQueryEditorViewModel ViewModel { get; }

    /// <summary>The confirmed values, after <see cref="ContentDialogResult.Primary"/>.</summary>
    public SavedQueryEditorResult? Result { get; private set; }

    private void SavedQueryEditorDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!ViewModel.Validate())
        {
            args.Cancel = true;
            return;
        }

        Result = ViewModel.ToResult();
    }
}

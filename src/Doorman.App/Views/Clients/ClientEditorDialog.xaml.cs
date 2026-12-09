using Doorman.App.Services;
using Doorman.App.ViewModels;
using Doorman.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>"Novo cliente" / "Editar cliente": name, kind and the connections the client may use.</summary>
public sealed partial class ClientEditorDialog : ContentDialog
{
    public ClientEditorDialog(
        string title,
        string actionText,
        string name,
        AiClientKind kind,
        IEnumerable<ConnectionOption> connections,
        IReadOnlyCollection<Guid> selected,
        bool readOnly = false)
    {
        ViewModel = new ClientEditorViewModel(name, kind, connections, selected, readOnly);
        InitializeComponent();
        Title = title;
        PrimaryButtonText = actionText;
        CloseButtonText = Loc.Get("Clients", "CancelButton");
    }

    public ClientEditorViewModel ViewModel { get; }

    /// <summary>The confirmed values, after <see cref="ContentDialogResult.Primary"/>.</summary>
    public ClientEditorResult? Result { get; private set; }

    private void ClientEditorDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!ViewModel.Validate())
        {
            args.Cancel = true;
            return;
        }

        Result = ViewModel.ToResult();
    }
}

using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>Preview of a ".doorman" or JSON file: which connections to import and what to do with name conflicts.</summary>
public sealed partial class ImportConnectionsDialog : ContentDialog
{
    public ImportConnectionsDialog(ConnectionImportViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        Title = Loc.Get("Connections", "ImportTitle");
        PrimaryButtonText = Loc.Get("Connections", "ImportAction");
        CloseButtonText = Loc.Get("Connections", "CancelButton");
        SummaryText.Text = Loc.Get("Connections", "ImportSummary");
    }

    public ConnectionImportViewModel ViewModel { get; }
}

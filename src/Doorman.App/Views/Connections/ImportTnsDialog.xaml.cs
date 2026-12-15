using Doorman.App.Services;
using Doorman.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.Views;

/// <summary>Aliases of the tnsnames.ora files found: which ones become (disabled) connections.</summary>
public sealed partial class ImportTnsDialog : ContentDialog
{
    public ImportTnsDialog(TnsImportViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        Title = Loc.Get("Connections", "TnsImportTitle");
        PrimaryButtonText = Loc.Get("Connections", "ImportAction");
        CloseButtonText = Loc.Get("Connections", "CancelButton");
    }

    public TnsImportViewModel ViewModel { get; }
}

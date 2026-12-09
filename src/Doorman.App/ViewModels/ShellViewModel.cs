using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;

namespace Doorman.App.ViewModels;

/// <summary>State of the shell (navigation frame, header row). The pause and lock commands come from <see cref="Status"/>.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    public ShellViewModel(AppStatusViewModel status) => Status = status;

    public AppStatusViewModel Status { get; }

    /// <summary>Title shown in the header row above the content, for the current page.</summary>
    [ObservableProperty]
    public partial string PageTitle { get; set; } = "";

    /// <summary>Called by the shell when it navigates to the page with this tag (Dashboard, Connections...).</summary>
    public void ShowPage(string tag) => PageTitle = Loc.Get("Shell", "PageTitle" + tag);
}

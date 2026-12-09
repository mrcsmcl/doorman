using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Doorman.App.ViewModels;

/// <summary>Commands of the tray icon. Pause and lock live in <see cref="AppStatusViewModel"/> and are shared with the window.</summary>
public sealed partial class TrayViewModel : ObservableObject
{
    public TrayViewModel(AppStatusViewModel status) => Status = status;

    public AppStatusViewModel Status { get; }

    [RelayCommand]
    private void Show() => App.Current.ShowWindow();

    [RelayCommand]
    private async Task QuitAsync() => await App.Current.ShutdownAsync();
}

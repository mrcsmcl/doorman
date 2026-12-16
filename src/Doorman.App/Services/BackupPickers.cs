using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Doorman.App.Services;

/// <summary>File and folder pickers for the backup screens. Each returns the chosen path, or null when the person cancels.</summary>
internal static class BackupPickers
{
    public static async Task<string?> SaveFileAsync(string suggestedName)
    {
        var picker = new FileSavePicker { SuggestedFileName = suggestedName };
        picker.FileTypeChoices.Add(Loc.Get("Connections", "FileTypeName"), new List<string> { ".doorman" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        return (await picker.PickSaveFileAsync())?.Path;
    }

    public static async Task<string?> OpenFileAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".doorman");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public static async Task<string?> FolderAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Current.Window!));
        return (await picker.PickSingleFolderAsync())?.Path;
    }
}

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.ClientConfig;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>
/// The "Configurar automaticamente" part of the token dialog: detected tools, what writing would change,
/// and the buttons that write. It only exists while the token is known (after create or regenerate).
/// </summary>
public sealed partial class ClientConfigureViewModel : ObservableObject
{
    private readonly ClientsViewModel _owner;
    private readonly Guid _clientId;
    private readonly AiClientKind _kind;
    private readonly string _token;

    internal ClientConfigureViewModel(ClientsViewModel owner, Guid clientId, AiClientKind kind, string token)
    {
        _owner = owner;
        _clientId = clientId;
        _kind = kind;
        _token = token;
        Reload(preselectKind: true);
    }

    public ObservableCollection<ConfigToolItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool HasItems { get; set; }

    /// <summary>True when Doorman already wrote this client's files: the token change can update them.</summary>
    [ObservableProperty]
    public partial bool HasStored { get; set; }

    [ObservableProperty]
    public partial string StoredText { get; set; } = "";

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasStatus { get; set; }

    [RelayCommand]
    private void Apply()
    {
        var chosen = Items.Where(item => item.IsSelected).Select(item => item.Target).ToArray();
        if (chosen.Length == 0)
        {
            return;
        }

        ShowResults(_owner.ApplyConfig(_clientId, chosen, _token));
        Reload(preselectKind: false);
    }

    [RelayCommand]
    private void Refresh()
    {
        ShowResults(_owner.RefreshConfig(_clientId, _token));
        Reload(preselectKind: false);
    }

    private void Reload(bool preselectKind)
    {
        var stored = _owner.StoredTargets(_clientId);
        Items.Clear();
        foreach (var (target, preview) in _owner.PreviewConfig(_token))
        {
            Items.Add(new ConfigToolItemViewModel(target, preview, preselectKind && stored.Count == 0 && target.Tool == _kind));
        }

        HasItems = Items.Count > 0;
        HasStored = stored.Count > 0;
        StoredText = stored.Count > 0 ? Loc.Format("Clients", "ConfigStored", stored.Count) : "";
    }

    private void ShowResults(IReadOnlyList<ConfigWriteResult> results)
    {
        StatusText = string.Join(
            Environment.NewLine,
            results.Select(result => Loc.Format(
                "Clients",
                "ConfigResultLine",
                Loc.Enum(result.Tool),
                Loc.Get("Clients", "ConfigResult_" + result.Outcome))));
        HasStatus = StatusText.Length > 0;
    }
}

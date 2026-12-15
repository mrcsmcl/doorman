using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.ClientConfig;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One detected AI tool file in the "Configurar automaticamente" list.</summary>
public sealed partial class ConfigToolItemViewModel : ObservableObject
{
    internal ConfigToolItemViewModel(ConfigFileTarget target, ConfigPreview preview, bool selected)
    {
        Target = target;
        ToolText = Loc.Enum(target.Tool);
        FilePath = target.FilePath;
        CanSelect = preview.Outcome == ConfigOutcome.Written;
        StateText = Loc.Get("Clients", StateKey(preview));
        Diff = preview.Diff;
        HasDiff = preview.Diff.Length > 0;
        IsSelected = selected && CanSelect;
    }

    internal ConfigFileTarget Target { get; }

    public string ToolText { get; }

    public string FilePath { get; }

    public string StateText { get; }

    public string Diff { get; }

    public bool HasDiff { get; }

    /// <summary>False when writing would change nothing, or the file must not be touched.</summary>
    public bool CanSelect { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    private static string StateKey(ConfigPreview preview) => preview.Outcome switch
    {
        ConfigOutcome.Written when preview.EntryExists => "ConfigState_Update",
        ConfigOutcome.Written => "ConfigState_New",
        ConfigOutcome.AlreadyUpToDate => "ConfigState_UpToDate",
        ConfigOutcome.InvalidFile => "ConfigState_Invalid",
        ConfigOutcome.UnsupportedFormat => "ConfigState_Unsupported",
        _ => "ConfigState_Failed",
    };
}

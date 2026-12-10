using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One line of the connection checklist in the client dialog.</summary>
public sealed partial class ConnectionCheck : ObservableObject
{
    public ConnectionCheck(Guid id, string name, bool isSelected)
    {
        Id = id;
        Name = name;
        IsSelected = isSelected;
    }

    public Guid Id { get; }

    public string Name { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>What the client dialog returns when the user confirms it.</summary>
public sealed record ClientEditorResult(string Name, AiClientKind Kind, IReadOnlyList<Guid> ConnectionIds, bool ReadOnly);

/// <summary>Form state of the "Novo cliente" and "Editar cliente" dialog.</summary>
public sealed partial class ClientEditorViewModel : ObservableObject
{
    private static readonly AiClientKind[] KindOrder =
    [
        AiClientKind.ClaudeCode,
        AiClientKind.ClaudeDesktop,
        AiClientKind.Cursor,
        AiClientKind.VsCode,
        AiClientKind.CodexCli,
        AiClientKind.GeminiCli,
        AiClientKind.Other,
    ];

    public ClientEditorViewModel(string name, AiClientKind kind, IEnumerable<ConnectionOption> connections, IReadOnlyCollection<Guid> selected, bool readOnly = false)
    {
        Name = name;
        ReadOnly = readOnly;
        KindIndex = Array.IndexOf(KindOrder, kind);
        ScopeIndex = selected.Count == 0 ? 0 : 1;
        KindLabels = KindOrder.Select(item => Loc.Enum(item)).ToArray();
        ScopeLabels = new[] { Loc.Get("Clients", "AllConnections"), Loc.Get("Clients", "ScopeChoose") };
        Connections = connections.Select(option => new ConnectionCheck(option.Id, option.Name, selected.Contains(option.Id))).ToArray();
    }

    public IReadOnlyList<string> KindLabels { get; }

    public IReadOnlyList<string> ScopeLabels { get; }

    public IReadOnlyList<ConnectionCheck> Connections { get; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string NameError { get; set; } = "";

    [ObservableProperty]
    public partial string ConnectionsError { get; set; } = "";

    [ObservableProperty]
    public partial int KindIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChoosingConnections))]
    public partial int ScopeIndex { get; set; }

    [ObservableProperty]
    public partial bool ReadOnly { get; set; }

    public bool ChoosingConnections => ScopeIndex == 1;

    /// <summary>Checks the form; shows the errors next to the fields and returns false when something is missing.</summary>
    public bool Validate()
    {
        var valid = true;
        if (Name.Trim().Length == 0)
        {
            NameError = Loc.Get("Clients", "NameRequired");
            valid = false;
        }
        else
        {
            NameError = "";
        }

        if (ChoosingConnections && Connections.All(connection => !connection.IsSelected))
        {
            ConnectionsError = Loc.Get("Clients", "ChooseConnections");
            valid = false;
        }
        else
        {
            ConnectionsError = "";
        }

        return valid;
    }

    public ClientEditorResult ToResult() => new(
        Name.Trim(),
        KindOrder[KindIndex],
        ChoosingConnections
            ? Connections.Where(connection => connection.IsSelected).Select(connection => connection.Id).ToArray()
            : Array.Empty<Guid>(),
        ReadOnly);
}

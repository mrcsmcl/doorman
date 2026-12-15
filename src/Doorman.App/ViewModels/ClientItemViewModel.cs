using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One client card on the Clientes de IA screen.</summary>
public sealed partial class ClientItemViewModel : ObservableObject
{
    private readonly ClientsViewModel _owner;

    internal ClientItemViewModel(ClientsViewModel owner, AiClient client, IReadOnlyDictionary<Guid, string> connectionNames, DateTimeOffset now)
    {
        _owner = owner;
        Id = client.Id;
        Update(client, connectionNames, now);
    }

    public Guid Id { get; }

    public AiClientKind Kind { get; private set; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string KindText { get; set; } = "";

    [ObservableProperty]
    public partial string Glyph { get; set; } = "";

    /// <summary>First characters of the token, e.g. "dmn_ab12…".</summary>
    [ObservableProperty]
    public partial string TokenText { get; set; } = "";

    [ObservableProperty]
    public partial string LastSeenText { get; set; } = "";

    [ObservableProperty]
    public partial string ConnectionsText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial bool ReadOnly { get; set; }

    internal void Update(AiClient client, IReadOnlyDictionary<Guid, string> connectionNames, DateTimeOffset now)
    {
        Kind = client.Kind;
        Name = client.Name;
        KindText = Loc.Enum(client.Kind);
        Glyph = GlyphFor(client.Kind);
        TokenText = Loc.Format("Clients", "TokenStart", client.TokenPrefix);
        LastSeenText = client.LastSeenAt is { } seen
            ? Loc.Format("Clients", "LastSeen", RelativeTime.Describe(seen, now))
            : Loc.Get("Clients", "NeverSeen");
        ConnectionsText = ConnectionsFor(client.AllowedConnectionIds, connectionNames);
        IsEnabled = client.IsEnabled;
        ReadOnly = client.ReadOnly;
    }

    private static string ConnectionsFor(IReadOnlyList<Guid> allowed, IReadOnlyDictionary<Guid, string> names)
    {
        if (allowed.Count == 0)
        {
            return Loc.Get("Clients", "AllConnections");
        }

        var listed = allowed.Where(names.ContainsKey).Select(id => names[id]).ToArray();
        return listed.Length == 0 ? Loc.Get("Clients", "AllConnections") : string.Join(", ", listed);
    }

    private static string GlyphFor(AiClientKind kind) => kind switch
    {
        AiClientKind.ClaudeDesktop => "",
        AiClientKind.Other => "",
        _ => "",
    };

    [RelayCommand]
    private void Edit() => _owner.RequestEdit(this);

    [RelayCommand]
    private void ShowConfig() => _owner.RequestShowConfig(this);

    [RelayCommand]
    private void Regenerate() => _owner.RequestRegenerate(this);

    [RelayCommand]
    private void Configure() => _owner.RequestConfigure(this);

    [RelayCommand]
    private void Delete() => _owner.RequestDelete(this);
}

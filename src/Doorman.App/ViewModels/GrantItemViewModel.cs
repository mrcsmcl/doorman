using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One active grant ("liberação") on the "Em uso" screen: who, where, what, time left and Revogar.</summary>
public sealed partial class GrantItemViewModel : ObservableObject
{
    private readonly Action<Guid> _revoke;

    /// <param name="grant">The active grant.</param>
    /// <param name="clientName">Name of the client the grant belongs to.</param>
    /// <param name="revoke">Called with the grant id when Revogar is pressed.</param>
    public GrantItemViewModel(ApprovalGrant grant, string clientName, Action<Guid> revoke)
    {
        Id = grant.Id;
        ExpiresAt = grant.ExpiresAt;
        _revoke = revoke;
        ClientName = clientName;
        ConnectionName = grant.ConnectionName;
        OperationsText = Formatting.OperationList(grant.Operations);
        ObjectsText = string.Join(", ", grant.Objects);
        Refresh(DateTimeOffset.UtcNow);
    }

    public Guid Id { get; }

    public DateTimeOffset ExpiresAt { get; }

    public string ClientName { get; }

    public string ConnectionName { get; }

    /// <summary>Statement kinds covered, e.g. "Atualizar".</summary>
    public string OperationsText { get; }

    /// <summary>Tables covered, as the analyzer reported them, e.g. "VENDAS.CLIENTES".</summary>
    public string ObjectsText { get; }

    /// <summary>"expira em 9:32", updated every second while the screen is open.</summary>
    [ObservableProperty]
    public partial string CountdownText { get; set; } = "";

    public void Refresh(DateTimeOffset now)
    {
        var remaining = ExpiresAt - now;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        CountdownText = Loc.Format("Approvals", "Countdown", $"{(int)remaining.TotalMinutes}:{remaining.Seconds:00}");
    }

    [RelayCommand]
    private void Revoke() => _revoke(Id);
}

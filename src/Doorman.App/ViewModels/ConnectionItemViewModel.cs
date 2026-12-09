using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>How long "Ativar por" keeps a connection on.</summary>
public enum ActivationOption
{
    OneHour,
    FourHours,
    EndOfDay,
    UntilOff,
}

/// <summary>One connection card on the Conexões screen. Refreshed in place when the list reloads.</summary>
public sealed partial class ConnectionItemViewModel : ObservableObject
{
    private readonly ConnectionsViewModel _owner;

    internal ConnectionItemViewModel(ConnectionsViewModel owner, ConnectionProfile profile, DateTimeOffset now)
    {
        _owner = owner;
        Id = profile.Id;
        Update(profile, now);
    }

    public Guid Id { get; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Description { get; set; } = "";

    [ObservableProperty]
    public partial string KindText { get; set; } = "";

    [ObservableProperty]
    public partial string EnvironmentText { get; set; } = "";

    [ObservableProperty]
    public partial Brush? EnvironmentBackground { get; set; }

    [ObservableProperty]
    public partial Brush? EnvironmentForeground { get; set; }

    /// <summary>True while the connection is on (IsEnabled and not past EnabledUntil).</summary>
    [ObservableProperty]
    public partial bool IsActive { get; set; }

    /// <summary>"Ativa até 14:30", "Ativa" or "Inativa".</summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial string LastUsedText { get; set; } = "";

    internal void Update(ConnectionProfile profile, DateTimeOffset now)
    {
        Name = profile.Name;
        Description = profile.Description;
        KindText = Loc.Enum(profile.Kind);
        EnvironmentText = Loc.Enum(profile.Environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(profile.Environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(profile.Environment);
        IsActive = profile.IsActiveAt(now);
        StatusText = IsActive ? ActiveStatus(profile.EnabledUntil, now) : Loc.Get("Connections", "StatusInactive");
        LastUsedText = profile.LastUsedAt is { } used
            ? Loc.Format("Connections", "LastUsed", RelativeTime.Describe(used, now))
            : Loc.Get("Connections", "NeverUsed");
    }

    private static string ActiveStatus(DateTimeOffset? until, DateTimeOffset now)
    {
        if (until is null)
        {
            return Loc.Get("Connections", "StatusActive");
        }

        var local = until.Value.ToLocalTime();
        var time = local.ToString("HH:mm", CultureInfo.CurrentCulture);
        return local.Date == now.ToLocalTime().Date
            ? Loc.Format("Connections", "StatusActiveUntil", time)
            : Loc.Format("Connections", "StatusActiveUntilDate", local.ToString("dd/MM", CultureInfo.CurrentCulture), time);
    }

    [RelayCommand]
    private void ActivateOneHour() => _owner.Activate(this, ActivationOption.OneHour);

    [RelayCommand]
    private void ActivateFourHours() => _owner.Activate(this, ActivationOption.FourHours);

    [RelayCommand]
    private void ActivateEndOfDay() => _owner.Activate(this, ActivationOption.EndOfDay);

    [RelayCommand]
    private void ActivateUntilOff() => _owner.Activate(this, ActivationOption.UntilOff);

    [RelayCommand]
    private void Edit() => _owner.RequestEdit(this);

    [RelayCommand]
    private void Duplicate() => _owner.Duplicate(this);

    [RelayCommand]
    private void Delete() => _owner.RequestDelete(this);
}

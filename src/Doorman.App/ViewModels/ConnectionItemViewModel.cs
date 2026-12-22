using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Doorman.Security;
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
    private const string SuccessGlyph = "\uEC61";
    private const string FailureGlyph = "\uEB90";

    private readonly ConnectionsViewModel _owner;

    /// <summary>Bumped whenever the test result is cleared, so a test still running cannot write a stale result.</summary>
    private int _testVersion;

    internal ConnectionItemViewModel(ConnectionsViewModel owner, ConnectionProfile profile, DateTimeOffset now)
    {
        _owner = owner;
        Id = profile.Id;
        Profile = profile;
        Update(profile, now);
    }

    public Guid Id { get; }

    /// <summary>The profile as last read from the repository (used by the search; never shown).</summary>
    internal ConnectionProfile Profile { get; private set; }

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

    /// <summary>Active only for a while: the card says until when. Otherwise the switch already tells the state.</summary>
    [ObservableProperty]
    public partial bool HasExpiry { get; set; }

    [ObservableProperty]
    public partial string LastUsedText { get; set; } = "";

    /// <summary>"Copiar senha" in the menu: only with a saved password (never with wallet or Windows login).</summary>
    [ObservableProperty]
    public partial bool CanCopyPassword { get; set; }

    /// <summary>"Copiar senha de gravação" in the menu: only when the connection has a user for writes with a saved password.</summary>
    [ObservableProperty]
    public partial bool CanCopyWritePassword { get; set; }

    /// <summary>Selection mode of the screen: the card shows a check box instead of its own controls.</summary>
    [ObservableProperty]
    public partial bool IsSelectionMode { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>"Testar conexão" is running for this card.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestRow))]
    public partial bool IsTesting { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestRow))]
    public partial bool HasTestResult { get; set; }

    public bool HasTestRow => IsTesting || HasTestResult;

    /// <summary>"Testando…", "Conectou em 85 ms" or "Não conectou: …" (first line of the error).</summary>
    [ObservableProperty]
    public partial string TestText { get; set; } = "";

    /// <summary>Tooltip of the result: the full error, or the server version. Null when there is nothing to add.</summary>
    [ObservableProperty]
    public partial string? TestDetail { get; set; }

    [ObservableProperty]
    public partial string TestGlyph { get; set; } = "";

    [ObservableProperty]
    public partial Brush? TestBrush { get; set; }

    internal void Update(ConnectionProfile profile, DateTimeOffset now)
    {
        // A result only stays while the connection is the one that was tested: switching it on or off, renaming
        // it or editing its rules keeps it; a new address, user, password or authentication mode clears it.
        if (!SameTarget(Profile, profile))
        {
            ClearTestResult();
        }

        Profile = profile;
        Name = profile.Name;
        Description = profile.Description;
        KindText = Loc.Enum(profile.Kind);
        EnvironmentText = Loc.Enum(profile.Environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(profile.Environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(profile.Environment);
        IsActive = profile.IsActiveAt(now);
        HasExpiry = IsActive && profile.EnabledUntil is not null;
        StatusText = IsActive ? ActiveStatus(profile.EnabledUntil, now) : Loc.Get("Connections", "StatusInactive");
        LastUsedText = profile.LastUsedAt is { } used
            ? Loc.Format("Connections", "LastUsed", RelativeTime.Describe(used, now))
            : Loc.Get("Connections", "NeverUsed");
        CanCopyPassword = PasswordClipboard.CanCopy(profile);
        CanCopyWritePassword = PasswordClipboard.CanCopyWrite(profile);
    }

    /// <summary>Starts a test: shows the running state. Returns the token to pass to <see cref="CompleteTest"/>.</summary>
    internal int BeginTest()
    {
        _testVersion++;
        IsTesting = true;
        HasTestResult = false;
        TestText = Loc.Get("Connections", "TestRunning");
        TestDetail = null;
        TestBrush = Formatting.Brush("TextFillColorSecondaryBrush");
        return _testVersion;
    }

    /// <summary>Shows the outcome, unless the result was cleared (or another test started) in the meantime.</summary>
    internal void CompleteTest(int version, bool succeeded, string text, string? detail)
    {
        if (version != _testVersion)
        {
            return;
        }

        IsTesting = false;
        HasTestResult = true;
        TestText = text;
        TestDetail = string.IsNullOrEmpty(detail) ? null : detail;
        TestGlyph = succeeded ? SuccessGlyph : FailureGlyph;
        TestBrush = Formatting.Brush(succeeded ? "DoormanSuccessBrush" : "DoormanCriticalBrush");
    }

    /// <summary>Hides the running state of a test that will not report (the screen was left).</summary>
    internal void AbandonTest(int version)
    {
        if (version == _testVersion)
        {
            ClearTestResult();
        }
    }

    internal void ClearTestResult()
    {
        _testVersion++;
        IsTesting = false;
        HasTestResult = false;
        TestText = "";
        TestDetail = null;
    }

    partial void OnIsSelectedChanged(bool value) => _owner.OnItemSelectionChanged();

    /// <summary>Same database, same credentials: what a connection test depends on.</summary>
    private static bool SameTarget(ConnectionProfile before, ConnectionProfile after) =>
        before.Kind == after.Kind
        && before.DataSource == after.DataSource
        && before.Database == after.Database
        && before.TnsAlias == after.TnsAlias
        && before.ExtraOptions == after.ExtraOptions
        && before.Username == after.Username
        && before.UseWindowsAuthentication == after.UseWindowsAuthentication
        && before.UseWallet == after.UseWallet
        && (before.EncryptedPassword ?? []).AsSpan().SequenceEqual(after.EncryptedPassword ?? []);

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
    private void Test() => _owner.Test(this);

    [RelayCommand]
    private void Edit() => _owner.RequestEdit(this);

    [RelayCommand]
    private void Duplicate() => _owner.Duplicate(this);

    [RelayCommand]
    private void CopyPassword() => _owner.RequestCopyPassword(this, writeUser: false);

    [RelayCommand]
    private void CopyWritePassword() => _owner.RequestCopyPassword(this, writeUser: true);

    [RelayCommand]
    private void Delete() => _owner.RequestDelete(this);
}

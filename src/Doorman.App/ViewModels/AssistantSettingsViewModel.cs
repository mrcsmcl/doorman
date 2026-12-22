using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Assistant;
using Doorman.Core;
using Microsoft.UI.Xaml.Controls;

namespace Doorman.App.ViewModels;

/// <summary>
/// The "Assistente" section of the Configurações screen. Switches and choices save at once; typed fields save when
/// the person leaves them (<see cref="Commit"/>). The key is only ever written, never read back.
/// </summary>
public sealed partial class AssistantSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly AssistantKeys _keys;
    private readonly AssistantService _assistant;
    private readonly IEventLog _events;
    private readonly CancellationTokenSource _closing = new();
    private bool _loading;

    public AssistantSettingsViewModel(ISettingsStore settings, AssistantKeys keys, AssistantService assistant, IEventLog events)
    {
        _settings = settings;
        _keys = keys;
        _assistant = assistant;
        _events = events;

        // Explicit array: collection expressions typed as IReadOnlyList are flagged by CsWinRT (CsWinRT1032).
        ProviderChoices = new SettingChoice[]
        {
            new((int)AssistantProvider.Anthropic, Loc.Enum(AssistantProvider.Anthropic)),
            new((int)AssistantProvider.OpenAiCompatible, Loc.Enum(AssistantProvider.OpenAiCompatible)),
        };
        Load();
    }

    public IReadOnlyList<SettingChoice> ProviderChoices { get; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial int Provider { get; set; }

    /// <summary>Empty means the provider's own address, shown as the placeholder.</summary>
    [ObservableProperty]
    public partial string Address { get; set; } = "";

    [ObservableProperty]
    public partial string AddressPlaceholder { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAddressError))]
    public partial string AddressError { get; set; } = "";

    public bool HasAddressError => AddressError.Length > 0;

    [ObservableProperty]
    public partial string Model { get; set; } = "";

    [ObservableProperty]
    public partial string FastModel { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<string> ModelSuggestions { get; set; } = Array.Empty<string>();

    /// <summary>Key being typed. Cleared as soon as it is saved.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveKey))]
    public partial string NewKey { get; set; } = "";

    public bool CanSaveKey => !string.IsNullOrWhiteSpace(NewKey);

    [ObservableProperty]
    public partial string KeyStatusText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasKey { get; set; }

    /// <summary>Bound to the NumberBox, hence double. NaN when the box is empty.</summary>
    [ObservableProperty]
    public partial double DailyLimit { get; set; }

    [ObservableProperty]
    public partial string CallsTodayText { get; set; } = "";

    [ObservableProperty]
    public partial bool SendSamples { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTest))]
    public partial bool IsTesting { get; set; }

    public bool CanTest => !IsTesting;

    [ObservableProperty]
    public partial bool HasResult { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity ResultSeverity { get; set; }

    [ObservableProperty]
    public partial string ResultText { get; set; } = "";

    /// <summary>Shows what is saved. Also called after a backup is restored.</summary>
    public void Load()
    {
        _loading = true;
        try
        {
            var settings = _settings.Load();
            IsEnabled = settings.AssistantEnabled;
            Provider = (int)settings.AssistantProvider;
            Address = settings.AssistantAddress;
            Model = settings.AssistantModel;
            FastModel = settings.AssistantFastModel;
            DailyLimit = settings.AssistantDailyLimit;
            SendSamples = settings.AssistantSendSamples;
            AddressError = "";
        }
        finally
        {
            _loading = false;
        }

        Refresh();
    }

    /// <summary>
    /// Saves the typed fields. False when the address is not valid: it stays on the screen with the reason and the
    /// saved one does not change.
    /// </summary>
    public bool Commit()
    {
        var settings = _settings.Load();
        var address = Address.Trim();
        var isValid = AssistantEndpoint.TryCreate(settings.AssistantProvider, address) is not null;
        AddressError = isValid ? "" : Loc.Enum(AssistantError.InvalidAddress);

        // An emptied model goes back to the default, when the provider has one.
        var hasDefaults = settings.AssistantProvider == AssistantProvider.Anthropic;
        var model = Model.Trim();
        var fastModel = FastModel.Trim();
        Model = model.Length == 0 && hasDefaults ? AssistantModels.DefaultMain : model;
        FastModel = fastModel.Length == 0 && hasDefaults ? AssistantModels.DefaultFast : fastModel;

        Save("Assistant", s => s with
        {
            AssistantAddress = isValid ? address : s.AssistantAddress,
            AssistantModel = Model,
            AssistantFastModel = FastModel,
        });
        Refresh();
        return isValid;
    }

    public void Dispose()
    {
        _closing.Cancel();
        _closing.Dispose();
    }

    partial void OnIsEnabledChanged(bool value) => Save("AssistantEnabled", s => s with { AssistantEnabled = value });

    partial void OnSendSamplesChanged(bool value) => Save("AssistantSendSamples", s => s with { AssistantSendSamples = value });

    partial void OnDailyLimitChanged(double value)
    {
        if (_loading || double.IsNaN(value))
        {
            return;
        }

        Save("AssistantDailyLimit", s => s with { AssistantDailyLimit = (int)Math.Clamp(Math.Round(value), 1, 10_000) });
        Refresh();
    }

    /// <summary>Address and models belong to the provider, so they start again with it. The saved key stays, unused.</summary>
    partial void OnProviderChanged(int value)
    {
        if (_loading)
        {
            return;
        }

        var provider = (AssistantProvider)value;
        var hasDefaults = provider == AssistantProvider.Anthropic;
        Save("AssistantProvider", s => s with
        {
            AssistantProvider = provider,
            AssistantAddress = "",
            AssistantModel = hasDefaults ? AssistantModels.DefaultMain : "",
            AssistantFastModel = hasDefaults ? AssistantModels.DefaultFast : "",
        });
        Load();
    }

    [RelayCommand]
    private void SaveKey()
    {
        if (Commit() && TrySaveKey())
        {
            HasResult = false;
        }
    }

    [RelayCommand]
    private void RemoveKey()
    {
        _keys.Remove();
        _events.Add(AppEventType.SettingsChanged, "AssistantKey");
        Refresh();
    }

    /// <summary>Saves what is typed and makes one real call with a fixed text.</summary>
    [RelayCommand]
    private async Task TestAsync()
    {
        if (IsTesting || !Commit() || (CanSaveKey && !TrySaveKey()))
        {
            return;
        }

        IsTesting = true;
        HasResult = false;
        try
        {
            await _assistant.TestAsync(_closing.Token);
            ShowResult(InfoBarSeverity.Success, Loc.Get("Settings", "AssistantTestOk"));
        }
        catch (AssistantException ex)
        {
            ShowResult(InfoBarSeverity.Error, Loc.Enum(ex.Error));
        }
        catch (OperationCanceledException)
        {
            // The person left the screen.
        }
        finally
        {
            IsTesting = false;
            Refresh();
        }
    }

    private bool TrySaveKey()
    {
        try
        {
            _keys.Save(_settings.Load(), NewKey);
        }
        catch (AssistantException ex)
        {
            ShowResult(InfoBarSeverity.Error, Loc.Enum(ex.Error));
            return false;
        }
        catch (VaultLockedException)
        {
            ShowResult(InfoBarSeverity.Error, Loc.Enum(AssistantError.VaultLocked));
            return false;
        }

        NewKey = "";
        _events.Add(AppEventType.SettingsChanged, "AssistantKey");
        Refresh();
        return true;
    }

    private void Refresh()
    {
        var settings = _settings.Load();
        AddressPlaceholder = AssistantEndpoint.DefaultAddress(settings.AssistantProvider);
        ModelSuggestions = AssistantModels.SuggestionsFor(settings.AssistantProvider);
        CallsTodayText = Loc.Format(
            "Settings", "AssistantCallsToday",
            _assistant.CallsToday.ToString("N0", Formatting.Culture),
            settings.AssistantDailyLimit.ToString("N0", Formatting.Culture));

        var state = _keys.GetState(settings);
        HasKey = state != AssistantKeyState.None;
        KeyStatusText = Loc.Enum(state);
    }

    private void Save(string name, Func<AppSettings, AppSettings> change)
    {
        if (_loading)
        {
            return;
        }

        var current = _settings.Load();
        var updated = change(current);
        if (updated != current)
        {
            _settings.Save(updated);
            _events.Add(AppEventType.SettingsChanged, name);
        }
    }

    private void ShowResult(InfoBarSeverity severity, string text)
    {
        ResultSeverity = severity;
        ResultText = text;
        HasResult = true;
    }
}

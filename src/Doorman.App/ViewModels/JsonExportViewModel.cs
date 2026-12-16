using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Security;

namespace Doorman.App.ViewModels;

/// <summary>
/// State of the "Exportar JSON" dialog and the export itself (docs/PLAN.md section 19). Connections with their rules,
/// permissions, instructions and saved queries; clients (without token) and settings are optional. Passwords in plain
/// text are off by default and need the master password again (or, without one, a typed word, which is a weak lock).
/// </summary>
public sealed partial class JsonExportViewModel : ObservableObject
{
    private readonly IConnectionRepository _connections;
    private readonly JsonExporter _exporter;
    private readonly PlaintextAccessGuard _guard;
    private readonly IEventLog _events;

    /// <summary>Issued when the person re-authenticated in this dialog; spent by the export.</summary>
    private PlaintextGrant? _grant;

    public JsonExportViewModel(
        IConnectionRepository connections,
        JsonExporter exporter,
        PlaintextAccessGuard guard,
        IEventLog events)
    {
        _connections = connections;
        _exporter = exporter;
        _guard = guard;
        _events = events;
        RequiresMasterPassword = guard.RequiresMasterPassword;
        ConfirmationWord = Loc.Get("Connections", "JsonConfirmWord");

        foreach (var profile in _connections.GetAll())
        {
            var item = new ExportItemViewModel(profile.Id, profile.Name, profile.Description, isSelected: true);
            item.PropertyChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(AnySelected));
                OnPropertyChanged(nameof(CanExport));
            };
            Items.Add(item);
        }
    }

    public ObservableCollection<ExportItemViewModel> Items { get; } = [];

    public bool AnySelected => Items.Any(item => item.IsSelected);

    [ObservableProperty]
    public partial bool IncludeClients { get; set; }

    [ObservableProperty]
    public partial bool IncludeSettings { get; set; }

    /// <summary>"Incluir senhas em texto aberto". Off by default.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport), nameof(ShowMasterPassword), nameof(ShowTypedConfirmation))]
    public partial bool IncludePasswords { get; set; }

    /// <summary>True when the vault has a master password: it is asked again. Otherwise a typed word is asked.</summary>
    public bool RequiresMasterPassword { get; }

    public bool ShowMasterPassword => IncludePasswords && RequiresMasterPassword;

    public bool ShowTypedConfirmation => IncludePasswords && !RequiresMasterPassword;

    /// <summary>Copied from the PasswordBox on each change; cleared when the dialog closes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    public partial string MasterPassword { get; set; } = "";

    /// <summary>The word to type when there is no master password ("SENHAS").</summary>
    public string ConfirmationWord { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport))]
    public partial string ConfirmationText { get; set; } = "";

    /// <summary>"Senha mestra incorreta." after a wrong one; empty otherwise.</summary>
    [ObservableProperty]
    public partial string AuthorizationError { get; set; } = "";

    public bool CanExport =>
        AnySelected
        && (!IncludePasswords
            || (RequiresMasterPassword
                ? MasterPassword.Length > 0
                : string.Equals(ConfirmationText.Trim(), ConfirmationWord, StringComparison.Ordinal)));

    /// <summary>Ticks only these connections (bulk "Exportar"); the others stay listed, unticked.</summary>
    public void Preselect(IReadOnlyCollection<Guid> connectionIds)
    {
        foreach (var item in Items)
        {
            item.IsSelected = connectionIds.Contains(item.Id);
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items)
        {
            item.IsSelected = true;
        }
    }

    /// <summary>
    /// Called by "Exportar". Without passwords there is nothing to check. With them: the master password typed again
    /// (checked off the UI thread), or the typed word. False keeps the dialog open with <see cref="AuthorizationError"/>.
    /// </summary>
    public async Task<bool> AuthorizeAsync()
    {
        AuthorizationError = "";
        _grant = null;
        if (!IncludePasswords)
        {
            return true;
        }

        if (RequiresMasterPassword)
        {
            var typed = MasterPassword;
            _grant = await Task.Run(() => _guard.WithMasterPassword(typed));
            if (_grant is null)
            {
                AuthorizationError = Loc.Get("Connections", "MasterPasswordWrong");
                return false;
            }

            return true;
        }

        _grant = _guard.WithTypedConfirmation(ConfirmationText, ConfirmationWord);
        return _grant is not null;
    }

    /// <summary>The choice made in the dialog. Only valid after <see cref="AuthorizeAsync"/> returned true.</summary>
    public JsonExportRequest CreateRequest() => new(
        Items.Where(item => item.IsSelected).Select(item => item.Id).ToList(),
        IncludeClients,
        IncludeSettings,
        IncludePasswords);

    /// <summary>
    /// Builds the file and writes it as UTF-8 without BOM. Records <see cref="AppEventType.PlaintextExported"/> (with
    /// passwords) or <see cref="AppEventType.BackupExported"/>, with how many connections and the file name only.
    /// Returns the number of connections written.
    /// </summary>
    public async Task<int> SaveAsync(JsonExportRequest request, string path)
    {
        var grant = _grant;
        _grant = null;
        var result = await Task.Run(() => _exporter.Export(request, grant));
        await File.WriteAllTextAsync(path, result.Content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var subject = Loc.Format(
            "Connections",
            result.PasswordsIncluded ? "JsonEventWithPasswords" : "JsonEventWithoutPasswords",
            result.ConnectionCount,
            Path.GetFileName(path));
        _events.Add(result.PasswordsIncluded ? AppEventType.PlaintextExported : AppEventType.BackupExported, subject);
        return result.ConnectionCount;
    }
}

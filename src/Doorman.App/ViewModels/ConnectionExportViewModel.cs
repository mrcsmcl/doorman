using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One line of the export checklist.</summary>
public sealed partial class ExportItemViewModel : ObservableObject
{
    public ExportItemViewModel(Guid id, string name, string description, bool isSelected)
    {
        Id = id;
        Name = name;
        Description = description;
        IsSelected = isSelected;
    }

    public Guid Id { get; }

    public string Name { get; }

    public string Description { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>What the export dialog returns: the chosen connections and the file password, or null to leave passwords out.</summary>
public sealed record ConnectionExportRequest(IReadOnlyList<Guid> ConnectionIds, string? Password);

/// <summary>
/// State of the "Exportar conexões" dialog and the export itself (docs/PLAN.md section 19). The file never contains
/// history, clients, settings or local state; passwords are included only when the person asks, under a file password.
/// </summary>
public sealed partial class ConnectionExportViewModel : ObservableObject
{
    public const int MinimumPasswordLength = 8;

    private readonly IConnectionRepository _connections;
    private readonly IConnectionPackageService _packages;
    private readonly IEventLog _events;

    public ConnectionExportViewModel(IConnectionRepository connections, IConnectionPackageService packages, IEventLog events)
    {
        _connections = connections;
        _packages = packages;
        _events = events;

        foreach (var profile in _connections.GetAll())
        {
            Items.Add(new ExportItemViewModel(profile.Id, profile.Name, profile.Description, isSelected: true));
        }

        foreach (var item in Items)
        {
            item.PropertyChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(AnySelected));
                OnPropertyChanged(nameof(CanExport));
            };
        }
    }

    public ObservableCollection<ExportItemViewModel> Items { get; } = [];

    public bool HasConnections => Items.Count > 0;

    public bool AnySelected => Items.Any(item => item.IsSelected);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport), nameof(PasswordError), nameof(PasswordsValid), nameof(ShowPasswordError))]
    public partial bool IncludePasswords { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport), nameof(PasswordError), nameof(PasswordsValid), nameof(ShowPasswordError))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExport), nameof(PasswordError), nameof(PasswordsValid), nameof(ShowPasswordError))]
    public partial string PasswordConfirmation { get; set; } = "";

    public bool PasswordsValid => Password.Length >= MinimumPasswordLength && Password == PasswordConfirmation;

    /// <summary>Validation message for the file password; empty when there is nothing to report.</summary>
    public string PasswordError
    {
        get
        {
            if (!IncludePasswords)
            {
                return "";
            }

            if (Password.Length > 0 && Password.Length < MinimumPasswordLength)
            {
                return Loc.Get("Setup", "PasswordTooShort");
            }

            if (PasswordConfirmation.Length > 0 && PasswordConfirmation != Password)
            {
                return Loc.Get("Setup", "PasswordMismatch");
            }

            return "";
        }
    }

    public bool ShowPasswordError => PasswordError.Length > 0;

    public bool CanExport => AnySelected && (!IncludePasswords || PasswordsValid);

    /// <summary>Ticks only these connections (bulk "Exportar" on the Conexões screen); the others stay listed, unticked.</summary>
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

    /// <summary>The choice made in the dialog. Only valid when <see cref="CanExport"/> is true.</summary>
    public ConnectionExportRequest CreateRequest() => new(
        Items.Where(item => item.IsSelected).Select(item => item.Id).ToList(),
        IncludePasswords ? Password : null);

    /// <summary>Builds the file content (PBKDF2 when passwords are included) and writes it as UTF-8 without BOM. Returns the number of connections written.</summary>
    public async Task<int> SaveAsync(ConnectionExportRequest request, string path)
    {
        var profiles = request.ConnectionIds
            .Select(id => _connections.GetById(id))
            .OfType<ConnectionProfile>()
            .ToList();

        var content = await Task.Run(() => _packages.Export(profiles, request.Password));
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        _events.Add(AppEventType.BackupExported, Path.GetFileName(path));
        return profiles.Count;
    }
}

using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>What to do with an imported connection whose name already exists. The order matches the ComboBox.</summary>
public enum ImportAction
{
    Rename,
    Replace,
    Skip,
}

/// <summary>One connection of the file, as shown in the import preview.</summary>
public sealed partial class ImportItemViewModel : ObservableObject
{
    internal ImportItemViewModel(
        ConnectionProfile profile,
        string? password,
        bool exists,
        string finalName,
        IReadOnlyList<string> actionLabels)
    {
        Profile = profile;
        Password = password;
        Exists = exists;
        FinalName = finalName;
        ActionLabels = actionLabels;
        IsSelected = true;
        ActionIndex = (int)ImportAction.Rename;

        KindText = Loc.Enum(profile.Kind);
        EnvironmentText = Loc.Enum(profile.Environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(profile.Environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(profile.Environment);
        PasswordText = Loc.Get(
            "Connections",
            profile.UseWallet ? "ImportWallet" : password is null ? "ImportNoPassword" : "ImportWithPassword");

        var writes = profile.Permissions.Allowed
            .Select(permission => SqlNames.Upper(permission.ToString()))
            .ToList();
        HasWrites = writes.Count > 0;
        WriteText = HasWrites
            ? Loc.Format("Connections", "ImportCanWrite", string.Join(", ", writes))
            : Loc.Get("Connections", "ImportReadOnly");
        WriteForeground = Formatting.Brush(HasWrites
            ? "DoormanCautionBrush"
            : "TextFillColorSecondaryBrush");
    }

    public ConnectionProfile Profile { get; }

    /// <summary>Plain-text password from the file, in memory only. Null when the file has none.</summary>
    public string? Password { get; }

    public string Name => Profile.Name;

    /// <summary>True when a connection with the same name already exists in this vault.</summary>
    public bool Exists { get; }

    /// <summary>Name used when the action is Rename: the same name, or "name (2)" and so on.</summary>
    public string FinalName { get; }

    public IReadOnlyList<string> ActionLabels { get; }

    public string KindText { get; }

    public string EnvironmentText { get; }

    public Brush? EnvironmentBackground { get; }

    public Brush? EnvironmentForeground { get; }

    public string PasswordText { get; }

    /// <summary>"Pode alterar: INSERT, UPDATE" or "Somente leitura".</summary>
    public string WriteText { get; }

    /// <summary>True when the file allows any write; the text is then shown as a caution.</summary>
    public bool HasWrites { get; }

    public Brush WriteForeground { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionHint))]
    public partial int ActionIndex { get; set; }

    /// <summary>What the chosen action will do, shown under the name.</summary>
    public string ActionHint => (ImportAction)ActionIndex switch
    {
        ImportAction.Rename when Exists => Loc.Format("Connections", "ImportWillBeNamed", FinalName),
        ImportAction.Replace => Loc.Get("Connections", "ImportWillReplace"),
        ImportAction.Skip => Loc.Get("Connections", "ImportWillSkip"),
        _ => Loc.Get("Connections", "ImportWillDisabled"),
    };

    public bool ShowConflict => Exists;
}

/// <summary>Counts after an import.</summary>
public sealed record ConnectionImportResult(int Created, int Replaced, int Failed);

/// <summary>
/// The import of a ".doorman" file: reads it (the file password is asked by the page), lists the connections for the
/// preview, resolves name conflicts and saves the chosen ones disabled, with their passwords encrypted by the local vault.
/// </summary>
public sealed partial class ConnectionImportViewModel : ObservableObject
{
    private readonly IConnectionRepository _connections;
    private readonly IConnectionPackageService _packages;
    private readonly IVault _vault;
    private readonly IEventLog _events;
    private readonly TimeProvider _time;

    public ConnectionImportViewModel(
        IConnectionRepository connections,
        IConnectionPackageService packages,
        IVault vault,
        IEventLog events,
        TimeProvider time)
    {
        _connections = connections;
        _packages = packages;
        _vault = vault;
        _events = events;
        _time = time;
        ActionLabels = new[]
        {
            Loc.Get("Connections", "ImportActionRename"),
            Loc.Get("Connections", "ImportActionReplace"),
            Loc.Get("Connections", "ImportActionSkip"),
        };
    }

    public ObservableCollection<ImportItemViewModel> Items { get; } = [];

    public IReadOnlyList<string> ActionLabels { get; }

    /// <summary>True when at least one connection is ticked and not skipped.</summary>
    public bool CanImport => Items.Any(item => item.IsSelected && (ImportAction)item.ActionIndex != ImportAction.Skip);

    public bool RequiresPassword(string content) => _packages.RequiresPassword(content);

    /// <summary>Parses the file. Runs PBKDF2 when the file has protected passwords: call it on a worker thread.</summary>
    public ConnectionPackage Read(string content, string? filePassword) => _packages.Read(content, filePassword);

    /// <summary>Fills the preview. Names that already exist default to "Renomear" with the first free "(n)" name.</summary>
    public void Prepare(ConnectionPackage package)
    {
        Items.Clear();
        var taken = new HashSet<string>(
            _connections.GetAll().Select(profile => profile.Name),
            StringComparer.OrdinalIgnoreCase);

        foreach (var item in package.Items)
        {
            var exists = taken.Contains(item.Profile.Name);
            var finalName = exists ? FreeName(item.Profile.Name, taken) : item.Profile.Name;
            taken.Add(finalName);

            var row = new ImportItemViewModel(item.Profile, item.Password, exists, finalName, ActionLabels);
            row.PropertyChanged += (_, _) => OnPropertyChanged(nameof(CanImport));
            Items.Add(row);
        }

        OnPropertyChanged(nameof(CanImport));
    }

    /// <summary>
    /// Saves the chosen connections. Each one is disabled, gets its password encrypted with the local vault and
    /// raises ConnectionCreated (new name) or ConnectionUpdated (replaced).
    /// </summary>
    public ConnectionImportResult Commit()
    {
        var created = 0;
        var replaced = 0;
        var failed = 0;

        foreach (var item in Items.Where(item => item.IsSelected && (ImportAction)item.ActionIndex != ImportAction.Skip))
        {
            try
            {
                var now = _time.GetUtcNow();
                var encrypted = item.Password is null ? null : _vault.Encrypt(item.Password);

                if ((ImportAction)item.ActionIndex == ImportAction.Replace && _connections.GetByName(item.Name) is { } existing)
                {
                    var profile = item.Profile with
                    {
                        Id = existing.Id,
                        CreatedAt = existing.CreatedAt,
                        UpdatedAt = now,
                        EncryptedPassword = encrypted,
                        IsEnabled = false,
                        EnabledUntil = null,
                        LastUsedAt = null,
                    };
                    _connections.Save(profile);
                    _events.Add(AppEventType.ConnectionUpdated, profile.Name);
                    replaced++;
                }
                else
                {
                    var name = (ImportAction)item.ActionIndex == ImportAction.Rename ? item.FinalName : item.Name;
                    var profile = item.Profile with
                    {
                        Name = name,
                        CreatedAt = now,
                        UpdatedAt = now,
                        EncryptedPassword = encrypted,
                        IsEnabled = false,
                        EnabledUntil = null,
                        LastUsedAt = null,
                    };
                    _connections.Save(profile);
                    _events.Add(AppEventType.ConnectionCreated, profile.Name);
                    created++;
                }
            }
            catch (InvalidOperationException)
            {
                // The name was taken after the preview was built: count it, keep importing the others.
                failed++;
            }
        }

        return new ConnectionImportResult(created, replaced, failed);
    }

    private string FreeName(string name, HashSet<string> taken)
    {
        var candidate = name;
        for (var number = 2; taken.Contains(candidate) || _connections.GetByName(candidate) is not null; number++)
        {
            candidate = Loc.Format("Connections", "ImportNameNumbered", name, number);
        }

        return candidate;
    }
}

/// <summary>Turns "CanWrite" into "CAN_WRITE", the same spelling the MCP tools use for permissions.</summary>
internal static class SqlNames
{
    public static string Upper(string name) =>
        Regex.Replace(name, "(?<!^)([A-Z])", "_$1").ToUpperInvariant();
}

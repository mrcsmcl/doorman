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
        string? writePassword,
        IReadOnlyList<SavedQuery> queries,
        bool exists,
        string finalName,
        IReadOnlyList<string> actionLabels)
    {
        Profile = profile;
        Password = password;
        WritePassword = writePassword;
        Queries = queries;
        QueriesText = queries.Count switch
        {
            0 => "",
            1 => Loc.Get("Connections", "ImportQueriesOne"),
            _ => Loc.Format("Connections", "ImportQueriesMany", queries.Count),
        };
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

    /// <summary>Plain-text password of the write user, in memory only. Null when the file has none.</summary>
    public string? WritePassword { get; }

    /// <summary>Saved queries that come with this connection (JSON files only).</summary>
    public IReadOnlyList<SavedQuery> Queries { get; }

    /// <summary>"2 consultas salvas"; empty when there are none.</summary>
    public string QueriesText { get; }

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

/// <summary>Counts after an import. <paramref name="Queries"/>: saved queries imported with the connections.</summary>
public sealed record ConnectionImportResult(int Created, int Replaced, int Failed, int Queries = 0);

/// <summary>
/// The import of a ".doorman" or JSON file: reads it (the file password is asked by the page), lists the connections
/// for the preview, resolves name conflicts and saves the chosen ones disabled, with their passwords encrypted by the
/// local vault and, from a JSON file, their saved queries (never approved). Clients and settings of a JSON file are
/// ignored: clients need a new token.
/// </summary>
public sealed partial class ConnectionImportViewModel : ObservableObject
{
    private readonly IConnectionRepository _connections;
    private readonly IConnectionPackageService _packages;
    private readonly IJsonExportService _json;
    private readonly ISavedQueryRepository _savedQueries;
    private readonly IVault _vault;
    private readonly IEventLog _events;
    private readonly TimeProvider _time;

    public ConnectionImportViewModel(
        IConnectionRepository connections,
        IConnectionPackageService packages,
        IJsonExportService json,
        ISavedQueryRepository savedQueries,
        IVault vault,
        IEventLog events,
        TimeProvider time)
    {
        _connections = connections;
        _packages = packages;
        _json = json;
        _savedQueries = savedQueries;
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

    /// <summary>Parses a JSON export. Throws <see cref="InvalidDataException"/> when it is not one.</summary>
    public FullBackup ReadJson(string content) => _json.Read(content);

    /// <summary>Fills the preview from a ".doorman" file.</summary>
    public void Prepare(ConnectionPackage package) => Prepare(package.Items, []);

    /// <summary>Fills the preview from a JSON file: its connections and their saved queries. Clients and settings are ignored.</summary>
    public void Prepare(FullBackup data) => Prepare(data.Connections, data.SavedQueries);

    /// <summary>Names that already exist default to "Renomear" with the first free "(n)" name.</summary>
    private void Prepare(IReadOnlyList<ConnectionPackageItem> items, IReadOnlyList<SavedQuery> queries)
    {
        Items.Clear();
        var taken = new HashSet<string>(
            _connections.GetAll().Select(profile => profile.Name),
            StringComparer.OrdinalIgnoreCase);
        var queriesByConnection = queries.ToLookup(query => query.ConnectionId);

        foreach (var item in items)
        {
            var exists = taken.Contains(item.Profile.Name);
            var finalName = exists ? FreeName(item.Profile.Name, taken) : item.Profile.Name;
            taken.Add(finalName);

            var row = new ImportItemViewModel(
                item.Profile,
                item.Password,
                item.WritePassword,
                queriesByConnection[item.Profile.Id].ToList(),
                exists,
                finalName,
                ActionLabels);
            row.PropertyChanged += (_, _) => OnPropertyChanged(nameof(CanImport));
            Items.Add(row);
        }

        OnPropertyChanged(nameof(CanImport));
    }

    /// <summary>
    /// Saves the chosen connections. Each one is disabled, gets its passwords encrypted with the local vault and
    /// raises ConnectionCreated (new name) or ConnectionUpdated (replaced). Their saved queries follow (see
    /// <see cref="SaveQueries"/>).
    /// </summary>
    public ConnectionImportResult Commit()
    {
        var created = 0;
        var replaced = 0;
        var failed = 0;
        var queries = 0;
        var chosen = Items.Where(item => item.IsSelected && (ImportAction)item.ActionIndex != ImportAction.Skip).ToList();
        var existingQueries = chosen.Any(item => item.Queries.Count > 0)
            ? _savedQueries.List().ToList()
            : [];
        var takenQueryNames = new HashSet<string>(existingQueries.Select(query => query.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var item in chosen)
        {
            try
            {
                var now = _time.GetUtcNow();
                var encrypted = item.Password is null ? null : _vault.Encrypt(item.Password);
                var encryptedWrite = item.WritePassword is null ? null : _vault.Encrypt(item.WritePassword);

                if ((ImportAction)item.ActionIndex == ImportAction.Replace && _connections.GetByName(item.Name) is { } existing)
                {
                    var profile = item.Profile with
                    {
                        Id = existing.Id,
                        CreatedAt = existing.CreatedAt,
                        UpdatedAt = now,
                        EncryptedPassword = encrypted,
                        EncryptedWritePassword = encryptedWrite,
                        IsEnabled = false,
                        EnabledUntil = null,
                        LastUsedAt = null,
                    };
                    _connections.Save(profile);
                    _events.Add(AppEventType.ConnectionUpdated, profile.Name);
                    replaced++;
                    queries += SaveQueries(item, profile.Id, existingQueries, takenQueryNames, ref failed);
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
                        EncryptedWritePassword = encryptedWrite,
                        IsEnabled = false,
                        EnabledUntil = null,
                        LastUsedAt = null,
                    };
                    _connections.Save(profile);
                    _events.Add(AppEventType.ConnectionCreated, profile.Name);
                    created++;
                    queries += SaveQueries(item, profile.Id, [], takenQueryNames, ref failed);
                }
            }
            catch (InvalidOperationException)
            {
                // The name was taken after the preview was built: count it, keep importing the others.
                failed++;
            }
        }

        return new ConnectionImportResult(created, replaced, failed, queries);
    }

    /// <summary>
    /// Saves the queries of an imported connection, pointing to <paramref name="connectionId"/>, always without approval
    /// (the file could have been edited). Replacing a connection replaces its queries of the same name; any other name
    /// already taken gets the first free "_n" suffix. Returns how many were saved; failures are added to
    /// <paramref name="failed"/>.
    /// </summary>
    private int SaveQueries(
        ImportItemViewModel item,
        Guid connectionId,
        IReadOnlyList<SavedQuery> replaceable,
        HashSet<string> taken,
        ref int failed)
    {
        var saved = 0;
        foreach (var query in item.Queries)
        {
            try
            {
                var now = _time.GetUtcNow();
                var current = replaceable.FirstOrDefault(existing =>
                    existing.ConnectionId == connectionId
                    && string.Equals(existing.Name, query.Name, StringComparison.OrdinalIgnoreCase));
                var toSave = current is not null
                    ? query with { Id = current.Id, Name = current.Name, CreatedAt = current.CreatedAt }
                    : query with { Id = Guid.NewGuid(), Name = FreeQueryName(query.Name, taken), CreatedAt = now };
                toSave = toSave with
                {
                    ConnectionId = connectionId,
                    SkipApproval = false,
                    ApprovedSqlHash = null,
                    UpdatedAt = now,
                };

                _savedQueries.Save(toSave);
                taken.Add(toSave.Name);
                _events.Add(AppEventType.SavedQueryChanged, toSave.Name);
                saved++;
            }
            catch (InvalidOperationException)
            {
                // The name was taken in the meantime: count it, keep importing the others.
                failed++;
            }
        }

        return saved;
    }

    /// <summary>The name itself when free, otherwise "name_2", "name_3"... (saved queries are called by name).</summary>
    private static string FreeQueryName(string name, HashSet<string> taken)
    {
        var candidate = name;
        for (var number = 2; taken.Contains(candidate); number++)
        {
            candidate = $"{name}_{number}";
        }

        return candidate;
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

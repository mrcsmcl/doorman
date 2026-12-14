using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.Core;
using Doorman.Providers;

namespace Doorman.App.ViewModels;

/// <summary>One alias of a tnsnames.ora in the import list.</summary>
public sealed partial class TnsAliasItemViewModel : ObservableObject
{
    internal TnsAliasItemViewModel(TnsImportCandidate candidate)
    {
        Entry = candidate.Entry;
        AlreadyRegistered = candidate.AlreadyRegistered;
        Alias = candidate.Entry.Alias;
        var extra = candidate.Entry.ExtraAddresses > 0 ? $" (+{candidate.Entry.ExtraAddresses})" : "";
        var service = candidate.Entry.Service is { } name ? "/" + name : "";
        Address = candidate.Entry.HostAndPort + service + extra;
        Folder = candidate.Entry.Folder;
        IsSelected = false;
    }

    internal TnsEntry Entry { get; }

    public string Alias { get; }

    /// <summary>"host:port/service (+N)".</summary>
    public string Address { get; }

    public string Folder { get; }

    public bool AlreadyRegistered { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>
/// Import from tnsnames.ora: lists the aliases of every file found, marks the ones already registered and creates
/// the chosen ones as disabled Oracle connections without a password.
/// </summary>
public sealed partial class TnsImportViewModel : ObservableObject
{
    private static readonly EnvironmentKind[] EnvironmentOrder =
        [EnvironmentKind.Development, EnvironmentKind.Staging, EnvironmentKind.Production];

    private readonly IConnectionRepository _connections;
    private readonly IEventLog _events;
    private readonly TimeProvider _time;
    private readonly List<TnsAliasItemViewModel> _all = [];

    public TnsImportViewModel(IConnectionRepository connections, IEventLog events, TimeProvider time)
    {
        _connections = connections;
        _events = events;
        _time = time;
        EnvironmentLabels = EnvironmentOrder.Select(kind => Loc.Enum(kind)).ToArray();
    }

    public IReadOnlyList<string> EnvironmentLabels { get; }

    /// <summary>Aliases matching the filter.</summary>
    public ObservableCollection<TnsAliasItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial int EnvironmentIndex { get; set; }

    [ObservableProperty]
    public partial bool SaveFullAddress { get; set; }

    [ObservableProperty]
    public partial string Filter { get; set; } = "";

    /// <summary>Shown when no file was found or nothing could be read.</summary>
    [ObservableProperty]
    public partial string EmptyText { get; set; } = "";

    /// <summary>Shown when some definitions were broken and skipped.</summary>
    [ObservableProperty]
    public partial string SkippedText { get; set; } = "";

    public bool CanImport => _all.Any(item => item.IsSelected);

    /// <summary>Reads every tnsnames.ora. Does file work: call it on a worker thread.</summary>
    public TnsReadResult Read() => TnsCatalog.ReadAll();

    public void Prepare(TnsReadResult read)
    {
        _all.Clear();
        foreach (var candidate in TnsImport.Plan(read.Entries, _connections.GetAll()))
        {
            var item = new TnsAliasItemViewModel(candidate);
            item.PropertyChanged += (_, _) => OnPropertyChanged(nameof(CanImport));
            _all.Add(item);
        }

        EmptyText = read.Entries.Count > 0
            ? ""
            : Loc.Get("Connections", read.Files.Count == 0 && read.UnreadableFiles.Count == 0 ? "TnsNoFiles" : "TnsNoAliases");
        SkippedText = read.SkippedEntries > 0 || read.UnreadableFiles.Count > 0
            ? Loc.Format("Connections", "TnsSkipped", read.SkippedEntries + read.UnreadableFiles.Count)
            : "";
        ApplyFilter();
        OnPropertyChanged(nameof(CanImport));
    }

    partial void OnFilterChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var text = Filter.Trim();
        Items.Clear();
        foreach (var item in _all.Where(i =>
                     text.Length == 0
                     || i.Alias.Contains(text, StringComparison.OrdinalIgnoreCase)
                     || i.Address.Contains(text, StringComparison.OrdinalIgnoreCase)))
        {
            Items.Add(item);
        }
    }

    /// <summary>Creates the ticked aliases as disabled connections; one ConnectionCreated event each.</summary>
    public ConnectionImportResult Commit()
    {
        var created = 0;
        var failed = 0;
        var environment = EnvironmentOrder[Math.Clamp(EnvironmentIndex, 0, EnvironmentOrder.Length - 1)];
        foreach (var item in _all.Where(i => i.IsSelected))
        {
            try
            {
                var profile = TnsImport.CreateProfile(
                    item.Entry,
                    environment,
                    SaveFullAddress,
                    name => _connections.GetByName(name) is not null,
                    _time.GetUtcNow());
                _connections.Save(profile);
                _events.Add(AppEventType.ConnectionCreated, profile.Name);
                created++;
            }
            catch (InvalidOperationException)
            {
                failed++;
            }
        }

        return new ConnectionImportResult(created, 0, failed);
    }
}

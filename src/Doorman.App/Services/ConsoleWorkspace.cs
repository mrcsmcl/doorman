using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Doorman.App.Services;

/// <summary>One editor tab of the Console: a .sql file or an unsaved script.</summary>
public sealed class ConsoleDocument
{
    internal ConsoleDocument(string id, string title, string? path, string text, string savedText, ConsoleFileFormat format)
    {
        Id = id;
        Title = title;
        Path = path;
        Text = text;
        SavedText = savedText;
        Format = format;
    }

    /// <summary>Tab id shared with the page ("t1", "t2"...).</summary>
    public string Id { get; }

    /// <summary>File name, or "Consulta N" for a script never saved.</summary>
    public string Title { get; set; }

    /// <summary>The file, or null for a script never saved.</summary>
    public string? Path { get; set; }

    /// <summary>What the editor holds now (the page sends it after each change).</summary>
    public string Text { get; set; }

    /// <summary>What the file holds (empty for a script never saved).</summary>
    public string SavedText { get; set; }

    internal ConsoleFileFormat Format { get; set; }

    /// <summary>Changes not in a file: different from the file, or a script never saved that has text.</summary>
    public bool IsDirty => Path is null ? Text.Length > 0 : !string.Equals(Text, SavedText, StringComparison.Ordinal);
}

/// <summary>A saved query to open in the Console ("Abrir no Console"), waiting for the Console page.</summary>
public sealed record ConsoleOpenRequest(string Title, string Sql, Guid ConnectionId);

/// <summary>
/// The Console's tabs, kept while the app runs and in "console\session.json" of the data folder (never in the vault), so
/// they come back when the Console opens again, even after a restart: the list of open files, the text of scripts never
/// saved and of files with unsaved changes, the active tab and the connection. Files are read again from disk; a file that
/// is gone keeps its last text as an unsaved script. The session is written atomically; a damaged one is ignored.
/// </summary>
public sealed class ConsoleWorkspace
{
    private const string SessionFileName = "session.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _folder;
    private readonly ILogger<ConsoleWorkspace> _logger;
    private readonly Queue<ConsoleOpenRequest> _pending = new();
    private bool _loaded;
    private int _nextId = 1;
    private int _nextUntitled = 1;

    public ConsoleWorkspace(string folder, ILogger<ConsoleWorkspace> logger)
    {
        _folder = folder;
        _logger = logger;
    }

    public List<ConsoleDocument> Documents { get; } = [];

    /// <summary>Id of the tab shown last.</summary>
    public string? ActiveId { get; set; }

    /// <summary>The connection picked last.</summary>
    public Guid? ConnectionId { get; set; }

    /// <summary>Values typed for parameters in this run of the app (memory only: they may be sensitive).</summary>
    internal Dictionary<string, ViewModels.ConsoleParameterValue> ParameterValues { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the session once per run of the app; later calls keep what is in memory.</summary>
    public async Task LoadAsync()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        SessionData? session = null;
        try
        {
            var path = System.IO.Path.Combine(_folder, SessionFileName);
            if (File.Exists(path))
            {
                session = JsonSerializer.Deserialize<SessionData>(await File.ReadAllTextAsync(path), JsonOptions);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("Console session not read ({ExceptionType}).", ex.GetType().Name);
        }

        foreach (var tab in session?.Tabs ?? [])
        {
            var document = await RestoreAsync(tab);
            if (document is not null)
            {
                Documents.Add(document);
                if (tab.Active)
                {
                    ActiveId = document.Id;
                }
            }
        }

        ConnectionId = session?.ConnectionId;
        _nextUntitled = Math.Max(_nextUntitled, (session?.NextUntitled ?? 1));
    }

    /// <summary>A new tab id ("t1", "t2"...).</summary>
    public string NewId() => "t" + _nextId++;

    /// <summary>A new empty script, "Consulta N".</summary>
    internal ConsoleDocument NewScript(string? title = null, string text = "")
    {
        var document = new ConsoleDocument(
            NewId(), title ?? Loc.Format("Console", "UntitledTitle", _nextUntitled++), null, text, "", ConsoleFileFormat.Default);
        Documents.Add(document);
        return document;
    }

    /// <summary>The tab of <paramref name="path"/> when it is already open.</summary>
    public ConsoleDocument? FindByPath(string path) =>
        Documents.FirstOrDefault(document => document.Path is not null
            && string.Equals(System.IO.Path.GetFullPath(document.Path), System.IO.Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>Queues a saved query for the Console page to open.</summary>
    public void RequestOpen(ConsoleOpenRequest request) => _pending.Enqueue(request);

    /// <summary>Takes the saved queries waiting to be opened.</summary>
    public IReadOnlyList<ConsoleOpenRequest> TakePendingOpens()
    {
        var requests = _pending.ToArray();
        _pending.Clear();
        return requests;
    }

    /// <summary>Writes the session file. Failures are logged (never their content) and otherwise ignored.</summary>
    public void Save()
    {
        if (!_loaded)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_folder);
            var session = new SessionData
            {
                ConnectionId = ConnectionId,
                NextUntitled = _nextUntitled,
                Tabs = Documents.Select(document => new SessionTab
                {
                    Title = document.Title,
                    Path = document.Path,

                    // A file's text is kept only while it has changes not saved; a script never saved always keeps it.
                    Text = document.Path is null || document.IsDirty ? document.Text : null,
                    CodePage = document.Format.CodePage,
                    HasBom = document.Format.HasBom,
                    Active = document.Id == ActiveId,
                }).ToList(),
            };
            var path = System.IO.Path.Combine(_folder, SessionFileName);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(session, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Console session not saved ({ExceptionType}).", ex.GetType().Name);
        }
    }

    private async Task<ConsoleDocument?> RestoreAsync(SessionTab tab)
    {
        if (tab.Path is null)
        {
            return new ConsoleDocument(NewId(), tab.Title ?? Loc.Format("Console", "UntitledTitle", _nextUntitled++), null, tab.Text ?? "", "", ConsoleFileFormat.Default);
        }

        try
        {
            var file = await ConsoleFiles.ReadAsync(tab.Path);
            if (file is not null)
            {
                return new ConsoleDocument(NewId(), System.IO.Path.GetFileName(tab.Path), tab.Path, tab.Text ?? file.Text, file.Text, file.Format);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is gone or locked: below, its last text stays as an unsaved script.
        }

        return tab.Text is null
            ? null
            : new ConsoleDocument(NewId(), System.IO.Path.GetFileName(tab.Path), null, tab.Text, "", new ConsoleFileFormat(tab.CodePage, tab.HasBom));
    }

    private sealed class SessionData
    {
        public List<SessionTab> Tabs { get; set; } = [];

        public Guid? ConnectionId { get; set; }

        public int NextUntitled { get; set; } = 1;
    }

    private sealed class SessionTab
    {
        public string? Title { get; set; }

        public string? Path { get; set; }

        public string? Text { get; set; }

        public int CodePage { get; set; } = 65001;

        public bool HasBom { get; set; }

        public bool Active { get; set; }
    }
}

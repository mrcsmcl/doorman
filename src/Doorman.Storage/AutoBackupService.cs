using System.Text.RegularExpressions;
using Doorman.Core;

namespace Doorman.Storage;

/// <summary>What <see cref="AutoBackupService.RunIfDue"/> did.</summary>
public enum AutoBackupStatus
{
    /// <summary>Switched off, or already done today.</summary>
    NotDue,

    Done,
    Failed,
}

public sealed record AutoBackupResult(AutoBackupStatus Status, string? FilePath = null, string? Error = null);

/// <summary>
/// Daily copy of <c>doorman.db</c> made with SQLite's online backup API (the database is in WAL mode, so the file is
/// never copied directly). Files are named <c>doorman-yyyyMMdd-HHmm.db</c>; after each successful copy the oldest files
/// with that name pattern, and only those, are deleted beyond the number to keep. A failure is recorded once as
/// <see cref="AppEventType.AutoBackupFailed"/> (repeated attempts with the same error stay quiet) and reported in the result.
/// </summary>
public sealed partial class AutoBackupService
{
    private readonly DoormanDatabase _database;
    private readonly ISettingsStore _settings;
    private readonly IEventLog _events;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private string? _lastError;

    public AutoBackupService(DoormanDatabase database, ISettingsStore settings, IEventLog events, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(events);
        _database = database;
        _settings = settings;
        _events = events;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Message of the last failed attempt; null after a success or before any attempt.</summary>
    public string? LastError
    {
        get
        {
            lock (_gate)
            {
                return _lastError;
            }
        }
    }

    /// <summary>Raised after every attempt that was made (not for <see cref="AutoBackupStatus.NotDue"/>).</summary>
    public event EventHandler? Attempted;

    /// <summary>True when the file name is one this service creates (and may delete).</summary>
    public static bool IsBackupFileName(string fileName) => FileNamePattern().IsMatch(fileName);

    /// <summary>True when a copy is on and none was made yet on the current (local) day.</summary>
    public bool IsDue()
    {
        var settings = _settings.Load();
        if (!settings.AutoBackupEnabled)
        {
            return false;
        }

        return settings.LastAutoBackupAt is not { } last
            || _time.GetLocalNow().Date > TimeZoneInfo.ConvertTime(last, _time.LocalTimeZone).Date;
    }

    /// <summary>Makes the copy when <see cref="IsDue"/>. Never throws for I/O problems: they come back as <see cref="AutoBackupStatus.Failed"/>.</summary>
    public AutoBackupResult RunIfDue() => IsDue() ? Run() : new AutoBackupResult(AutoBackupStatus.NotDue);

    /// <summary>Makes the copy now (when the feature is on), whatever the last run was.</summary>
    public AutoBackupResult RunNow() =>
        _settings.Load().AutoBackupEnabled ? Run() : new AutoBackupResult(AutoBackupStatus.NotDue);

    private AutoBackupResult Run()
    {
        lock (_gate)
        {
            AutoBackupResult result;
            try
            {
                result = new AutoBackupResult(AutoBackupStatus.Done, CopyAndRotate());
                _lastError = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or ArgumentException or NotSupportedException or Microsoft.Data.Sqlite.SqliteException)
            {
                result = new AutoBackupResult(AutoBackupStatus.Failed, Error: ex.Message);
                if (_lastError != ex.Message)
                {
                    _events.Add(AppEventType.AutoBackupFailed, ex.Message);
                }

                _lastError = ex.Message;
            }

            Attempted?.Invoke(this, EventArgs.Empty);
            return result;
        }
    }

    private string CopyAndRotate()
    {
        var settings = _settings.Load();
        if (string.IsNullOrWhiteSpace(settings.AutoBackupFolder))
        {
            throw new InvalidOperationException("No folder chosen for automatic backups.");
        }

        var folder = Path.GetFullPath(settings.AutoBackupFolder);
        Directory.CreateDirectory(folder);

        var now = _time.GetLocalNow();
        var name = $"doorman-{now:yyyyMMdd-HHmm}.db";
        var target = Path.Combine(folder, name);
        var temporary = target + ".tmp";
        try
        {
            _database.BackupTo(temporary);
            File.Move(temporary, target, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }

        _settings.Save(_settings.Load() with { LastAutoBackupAt = _time.GetUtcNow() });
        Rotate(folder, Math.Max(1, settings.AutoBackupKeep));
        return target;
    }

    /// <summary>Keeps the newest <paramref name="keep"/> files named like a backup; the name sorts by date.</summary>
    private static void Rotate(string folder, int keep)
    {
        var old = Directory.EnumerateFiles(folder)
            .Where(path => IsBackupFileName(Path.GetFileName(path)))
            .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
            .Skip(keep);
        foreach (var path in old)
        {
            // A file that cannot be removed now (open elsewhere) is retried after the next copy.
            TryDelete(path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [GeneratedRegex(@"^doorman-\d{8}-\d{4}\.db$")]
    private static partial Regex FileNamePattern();
}

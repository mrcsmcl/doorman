using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage.Tests;

/// <summary>Automatic copies: online backup with data still in the WAL, daily rule, rotation and the failure event.</summary>
public sealed class AutoBackupServiceTests : IDisposable
{
    private readonly TestDatabase _test = new();
    private readonly string _folder;
    private readonly SqliteSettingsStore _settings;
    private readonly SqliteEventLog _events;
    private readonly ClockStub _clock = new(new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero));
    private readonly AutoBackupService _service;

    public AutoBackupServiceTests()
    {
        _folder = Path.Combine(_test.Folder, "copies");
        _settings = new SqliteSettingsStore(_test.Database);
        _events = new SqliteEventLog(_test.Database);
        _service = new AutoBackupService(_test.Database, _settings, _events, _clock);
        _settings.Save(new AppSettings { AutoBackupEnabled = true, AutoBackupFolder = _folder, AutoBackupKeep = 3 });
    }

    public void Dispose() => _test.Dispose();

    [Fact]
    public void The_copy_has_data_that_was_still_in_the_wal()
    {
        using var open = _test.Database.OpenConnection();
        using (var write = open.CreateCommand())
        {
            write.CommandText = "INSERT INTO settings (key, value) VALUES ('probe', 'in-the-wal')";
            write.ExecuteNonQuery();
        }

        var wal = new FileInfo(_test.Database.Path + "-wal");
        Assert.True(wal.Exists && wal.Length > 0, "The test needs data that is only in the WAL.");

        var result = _service.RunIfDue();

        Assert.Equal(AutoBackupStatus.Done, result.Status);
        Assert.Equal("doorman-20261210-0930.db", Path.GetFileName(result.FilePath));
        Assert.Equal("in-the-wal", ReadProbe(result.FilePath!));
        Assert.False(File.Exists(result.FilePath + "-wal"));
        Assert.Equal(result.FilePath, Assert.Single(Directory.GetFiles(_folder)));
    }

    [Fact]
    public void It_runs_once_per_local_day()
    {
        Assert.True(_service.IsDue());
        Assert.Equal(AutoBackupStatus.Done, _service.RunIfDue().Status);
        Assert.NotNull(_settings.Load().LastAutoBackupAt);

        _clock.Advance(TimeSpan.FromHours(10));
        Assert.Equal(AutoBackupStatus.NotDue, _service.RunIfDue().Status);

        _clock.Advance(TimeSpan.FromHours(15));
        Assert.Equal(AutoBackupStatus.Done, _service.RunIfDue().Status);
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void Nothing_happens_while_it_is_off()
    {
        _settings.Save(_settings.Load() with { AutoBackupEnabled = false });

        Assert.Equal(AutoBackupStatus.NotDue, _service.RunIfDue().Status);
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public void Rotation_keeps_the_newest_and_deletes_only_files_named_like_a_backup()
    {
        Directory.CreateDirectory(_folder);
        foreach (var name in new[]
        {
            "doorman-20261201-0800.db", "doorman-20261202-0800.db", "doorman-20261203-0800.db", "doorman-20261204-0800.db",
            "doorman-20261205-0800.db",
        })
        {
            File.WriteAllText(Path.Combine(_folder, name), "old");
        }

        var unrelated = new[]
        {
            "doorman.db", "doorman-20261201-0800.db.tmp", "doorman-2026-12-01.db", "doorman-20261201-0800.db.bak",
            "outro-20261201-0800.db", "notas.txt", "doorman-20261201-08000.db",
        };
        foreach (var name in unrelated)
        {
            File.WriteAllText(Path.Combine(_folder, name), "keep me");
        }

        var result = _service.RunNow();

        Assert.Equal(AutoBackupStatus.Done, result.Status);
        var names = Directory.GetFiles(_folder).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(
            ["doorman-20261204-0800.db", "doorman-20261205-0800.db", "doorman-20261210-0930.db"],
            names.Where(name => name is not null && AutoBackupService.IsBackupFileName(name)));
        Assert.All(unrelated, name => Assert.Contains(name, names));
    }

    [Fact]
    public void The_data_folder_itself_can_be_the_destination_without_losing_the_database()
    {
        _settings.Save(_settings.Load() with { AutoBackupFolder = _test.Folder, AutoBackupKeep = 1 });

        _service.RunNow();
        _clock.Advance(TimeSpan.FromDays(1));
        _service.RunNow();

        Assert.True(File.Exists(_test.Database.Path));
        Assert.Single(Directory.GetFiles(_test.Folder, "doorman-*.db"));
    }

    [Fact]
    public void A_failure_is_recorded_once_and_does_not_leave_a_partial_file()
    {
        var blocker = Path.Combine(_test.Folder, "arquivo");
        File.WriteAllText(blocker, "not a folder");
        _settings.Save(_settings.Load() with { AutoBackupFolder = Path.Combine(blocker, "sub") });
        var attempts = 0;
        _service.Attempted += (_, _) => attempts++;

        var first = _service.RunNow();
        var second = _service.RunNow();

        Assert.Equal(AutoBackupStatus.Failed, first.Status);
        Assert.Equal(AutoBackupStatus.Failed, second.Status);
        Assert.NotNull(_service.LastError);
        Assert.Equal(2, attempts);
        var failed = _events.Query(null, null, AppEventType.AutoBackupFailed, 0, 10);
        Assert.Single(failed);
        Assert.Null(_settings.Load().LastAutoBackupAt);

        _settings.Save(_settings.Load() with { AutoBackupFolder = _folder });
        Assert.Equal(AutoBackupStatus.Done, _service.RunNow().Status);
        Assert.Null(_service.LastError);
    }

    [Fact]
    public void Without_a_folder_it_fails_with_the_event()
    {
        _settings.Save(_settings.Load() with { AutoBackupFolder = null });

        Assert.Equal(AutoBackupStatus.Failed, _service.RunIfDue().Status);
        Assert.Single(_events.Query(null, null, AppEventType.AutoBackupFailed, 0, 10));
    }

    private static string? ReadProbe(string path)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = 'probe'";
        return command.ExecuteScalar() as string;
    }

    private sealed class ClockStub(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

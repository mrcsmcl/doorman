using Doorman.Core;

namespace Doorman.Storage.Tests;

public sealed class SqliteSettingsStoreTests : IDisposable
{
    private readonly TestDatabase _test = new();
    private readonly SqliteSettingsStore _store;

    public SqliteSettingsStoreTests()
    {
        _store = new SqliteSettingsStore(_test.Database);
    }

    public void Dispose() => _test.Dispose();

    [Fact]
    public void Load_WhenEmpty_ReturnsDefaults()
    {
        var settings = _store.Load();

        Assert.Equal(new AppSettings(), settings);
        Assert.Equal(7410, settings.Port);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsNonDefaultValues()
    {
        var settings = new AppSettings
        {
            Port = 8123,
            StartServerWithApp = false,
            RequireClientToken = false,
            AutoLockMinutes = 0,
            LockWithWindows = false,
            HistoryRetentionDays = 0,
            ApprovalTimeoutSeconds = 45,
            Theme = AppTheme.Dark,
            StartWithWindows = true,
            StartMinimized = true,
            CloseToTray = false,
            NotifyBlockedRequests = true,
        };

        _store.Save(settings);
        var loaded = _store.Load();

        Assert.Equal(settings, loaded);
    }

    [Fact]
    public void Save_Twice_KeepsSingleRow()
    {
        _store.Save(new AppSettings { Port = 1 });
        _store.Save(new AppSettings { Port = 2 });

        Assert.Equal(2, _store.Load().Port);
        Assert.Equal(1L, _test.Scalar("SELECT COUNT(*) FROM settings WHERE key = 'app'"));
    }

    [Fact]
    public void Load_UnreadableValue_ReturnsDefaults()
    {
        _test.Execute("INSERT INTO settings (key, value) VALUES ('app', '{not json')");

        Assert.Equal(new AppSettings(), _store.Load());
    }

    [Fact]
    public void Save_RaisesChanged()
    {
        var raised = 0;
        _store.Changed += (_, _) => raised++;

        _store.Save(new AppSettings());

        Assert.Equal(1, raised);
    }
}

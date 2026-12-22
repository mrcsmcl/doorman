using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage.Tests;

/// <summary>Migration 4: the origin (AI or Console) of each history entry.</summary>
public sealed class SchemaV4Tests : IDisposable
{
    private readonly TestDatabase _test = new();

    public void Dispose() => _test.Dispose();

    /// <summary>Removes everything migrations 4 and later added, turning the file into a version 3 database.</summary>
    internal static void DropVersion4(TestDatabase test)
    {
        SchemaV5Tests.DropVersion5(test);
        test.Execute("ALTER TABLE history DROP COLUMN origin");
    }

    [Fact]
    public void FreshDatabase_IsAtCurrentVersion()
    {
        Assert.Equal(5L, _test.Scalar("SELECT version FROM schema_version"));
    }

    [Theory]
    [InlineData(RequestOrigin.Ai)]
    [InlineData(RequestOrigin.Console)]
    public void History_Origin_RoundTrips(RequestOrigin origin)
    {
        var history = new SqliteHistoryRepository(_test.Database);
        history.Add(TestData.Entry(TestData.Now) with { Origin = origin });

        var entry = Assert.Single(history.Query(new HistoryFilter()).Items);
        Assert.Equal(origin, entry.Origin);
    }

    [Fact]
    public void History_WithoutOrigin_IsAi()
    {
        var history = new SqliteHistoryRepository(_test.Database);
        history.Add(TestData.Entry(TestData.Now));

        Assert.Equal(RequestOrigin.Ai, Assert.Single(history.Query(new HistoryFilter()).Items).Origin);
        Assert.Equal("Ai", _test.Scalar("SELECT origin FROM history"));
    }

    [Fact]
    public void VersionThreeDatabase_UpgradesKeepingHistoryAsAi()
    {
        var history = new SqliteHistoryRepository(_test.Database);
        history.Add(TestData.Entry(TestData.Now, durationMs: 7));

        DropVersion4(_test);
        _test.Execute("UPDATE schema_version SET version = 3");
        SqliteConnection.ClearAllPools();

        var reopened = new DoormanDatabase(_test.Database.Path);
        reopened.Initialize();

        Assert.Equal(5L, _test.Scalar("SELECT version FROM schema_version"));
        var entry = Assert.Single(new SqliteHistoryRepository(reopened).Query(new HistoryFilter()).Items);
        Assert.Equal(7L, entry.DurationMs);
        Assert.Equal(RequestOrigin.Ai, entry.Origin);
    }

    [Fact]
    public void Settings_ConsoleLimits_HaveDefaultsAndRoundTrip()
    {
        var store = new SqliteSettingsStore(_test.Database);
        var defaults = store.Load();
        Assert.Equal(1000, defaults.ConsoleMaxRows);
        Assert.Equal(60, defaults.ConsoleTimeoutSeconds);

        store.Save(defaults with { ConsoleMaxRows = 5000, ConsoleTimeoutSeconds = 300 });

        var loaded = store.Load();
        Assert.Equal(5000, loaded.ConsoleMaxRows);
        Assert.Equal(300, loaded.ConsoleTimeoutSeconds);
    }
}

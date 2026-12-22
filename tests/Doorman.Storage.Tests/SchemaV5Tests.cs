using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage.Tests;

/// <summary>Migration 5: the AI assistant (permission per connection, history fields, key and call counter).</summary>
public sealed class SchemaV5Tests : IDisposable
{
    private readonly TestDatabase _test = new();

    public void Dispose() => _test.Dispose();

    /// <summary>Removes everything migration 5 added, turning the file into a version 4 database.</summary>
    internal static void DropVersion5(TestDatabase test)
    {
        test.Execute("ALTER TABLE connections DROP COLUMN assistant_allowed");
        foreach (var column in new[] { "provider", "model", "input_chars", "output_chars", "cost_usd" })
        {
            test.Execute($"ALTER TABLE history DROP COLUMN assistant_{column}");
        }
    }

    [Fact]
    public void VersionFourDatabase_AllowsTheAssistantOnlyInDevelopment()
    {
        var connections = new SqliteConnectionRepository(_test.Database);
        foreach (var environment in Enum.GetValues<EnvironmentKind>())
        {
            connections.Save(TestData.Connection(environment.ToString()) with { Environment = environment });
        }

        new SqliteHistoryRepository(_test.Database).Add(TestData.Entry(TestData.Now, durationMs: 7));
        DropVersion5(_test);
        _test.Execute("UPDATE schema_version SET version = 4");
        SqliteConnection.ClearAllPools();

        var reopened = new DoormanDatabase(_test.Database.Path);
        reopened.Initialize();

        Assert.Equal(5L, _test.Scalar("SELECT version FROM schema_version"));
        var migrated = new SqliteConnectionRepository(reopened);
        Assert.True(migrated.GetByName("Development")!.AllowsAssistant());
        Assert.False(migrated.GetByName("Staging")!.AllowsAssistant());
        Assert.False(migrated.GetByName("Production")!.AllowsAssistant());
        var entry = Assert.Single(new SqliteHistoryRepository(reopened).Query(new HistoryFilter()).Items);
        Assert.Equal(7L, entry.DurationMs);
        Assert.Null(entry.Assistant);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void Connection_AssistantAllowed_RoundTripsAndUpdates(bool? allowed)
    {
        var connections = new SqliteConnectionRepository(_test.Database);
        var profile = TestData.Connection() with { AssistantAllowed = allowed };
        connections.Save(profile with { AssistantAllowed = !(allowed ?? false) });
        connections.Save(profile);

        Assert.Equal(allowed, connections.GetById(profile.Id)!.AssistantAllowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0.001234")]
    public void History_Assistant_RoundTrips(string? cost)
    {
        var usage = new AssistantUsage(
            AssistantProvider.OpenAiCompatible, "modelo-local", 1200, 340,
            cost is null ? null : decimal.Parse(cost, System.Globalization.CultureInfo.InvariantCulture));
        var history = new SqliteHistoryRepository(_test.Database);
        history.Add(TestData.Entry(TestData.Now) with { Origin = RequestOrigin.Assistant, Assistant = usage });

        Assert.Equal(usage, Assert.Single(history.Query(new HistoryFilter()).Items).Assistant);
    }

    [Fact]
    public void Statistics_LeaveTheAssistantOut()
    {
        var history = new SqliteHistoryRepository(_test.Database);
        history.Add(TestData.Entry(TestData.Now, durationMs: 10));
        foreach (var outcome in new[] { RequestOutcome.Executed, RequestOutcome.Failed, RequestOutcome.Blocked })
        {
            history.Add(TestData.Entry(TestData.Now, outcome, durationMs: 9000) with { Origin = RequestOrigin.Assistant });
        }

        var stats = history.GetStats(TestData.Now.AddHours(-1), TestData.Now.AddHours(1));

        Assert.Equal(1, stats.Total);
        Assert.Equal(10, stats.AverageDurationMs);
        Assert.Equal(1, stats.PerHour.Sum(hour => hour.Executed + hour.NotExecuted));
        Assert.Equal(10L, Assert.Single(stats.SlowestToday).DurationMs);
        Assert.Empty(stats.BlockedByClient);
    }

    [Fact]
    public void Store_KeepsTheKeyApartFromTheSettings()
    {
        var store = new SqliteAssistantStore(_test.Database);
        var settings = new SqliteSettingsStore(_test.Database);
        Assert.Null(store.LoadEncryptedKey());

        store.SaveEncryptedKey([1, 2, 3]);
        settings.Save(settings.Load() with { AssistantEnabled = true });

        Assert.Equal([1, 2, 3], store.LoadEncryptedKey());
        store.SaveEncryptedKey(null);
        Assert.Null(store.LoadEncryptedKey());
        Assert.True(settings.Load().AssistantEnabled);
    }

    [Fact]
    public void Store_CountsCallsPerDayUpToTheLimit()
    {
        var store = new SqliteAssistantStore(_test.Database);
        var day = new DateOnly(2026, 12, 14);

        Assert.True(store.TryCountCall(day, 2));
        Assert.True(store.TryCountCall(day, 2));
        Assert.False(store.TryCountCall(day, 2));

        Assert.Equal(2, store.GetCallCount(day));
        Assert.Equal(0, store.GetCallCount(day.AddDays(1)));
        Assert.True(store.TryCountCall(day.AddDays(1), 2));
        Assert.Equal(1, store.GetCallCount(day.AddDays(1)));
    }
}

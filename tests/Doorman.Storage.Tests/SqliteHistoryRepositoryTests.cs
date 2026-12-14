using Doorman.Core;

namespace Doorman.Storage.Tests;

public sealed class SqliteHistoryRepositoryTests : IDisposable
{
    private readonly TestDatabase _test = new();
    private readonly SqliteHistoryRepository _repository;

    public SqliteHistoryRepositoryTests()
    {
        _repository = new SqliteHistoryRepository(_test.Database);
    }

    public void Dispose() => _test.Dispose();

    private static DateTimeOffset At(int hour, int minute) =>
        new(2026, 11, 27, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void Add_ReturnsIncreasingIds()
    {
        var first = _repository.Add(TestData.Entry(At(10, 0)));
        var second = _repository.Add(TestData.Entry(At(10, 1)));

        Assert.True(second > first);
    }

    [Fact]
    public void Add_RaisesAddedWithNewId()
    {
        HistoryEntry? raised = null;
        _repository.Added += (_, entry) => raised = entry;
        var entry = TestData.Entry(At(10, 0));

        var id = _repository.Add(entry);

        Assert.NotNull(raised);
        Assert.Equal(id, raised.Id);
        Assert.Equal("run_query", raised.Tool);
        Assert.Equal(0L, entry.Id);
    }

    [Fact]
    public void Add_RoundTripsAllFields()
    {
        var connectionId = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var entry = new HistoryEntry
        {
            Timestamp = At(9, 30),
            ClientId = clientId,
            ClientName = "Claude",
            ConnectionId = connectionId,
            ConnectionName = "VENDAS Dev",
            Tool = "execute_sql",
            Operations = "Update,Select",
            EncryptedSql = [1, 2],
            DurationMs = 42,
            RowCount = 5,
            AffectedRows = 3,
            Outcome = RequestOutcome.Blocked,
            Reason = BlockReason.PermissionDenied,
            ReasonDetail = "Update",
            EncryptedError = [3, 4],
        };

        var id = _repository.Add(entry);
        var stored = Assert.Single(_repository.Query(new HistoryFilter()).Items);

        Assert.Equal(id, stored.Id);
        Assert.Equal(entry.Timestamp, stored.Timestamp);
        Assert.Equal(clientId, stored.ClientId);
        Assert.Equal("Claude", stored.ClientName);
        Assert.Equal(connectionId, stored.ConnectionId);
        Assert.Equal("VENDAS Dev", stored.ConnectionName);
        Assert.Equal("execute_sql", stored.Tool);
        Assert.Equal("Update,Select", stored.Operations);
        Assert.Equal(new byte[] { 1, 2 }, stored.EncryptedSql);
        Assert.Equal(42L, stored.DurationMs);
        Assert.Equal(5, stored.RowCount);
        Assert.Equal(3, stored.AffectedRows);
        Assert.Equal(RequestOutcome.Blocked, stored.Outcome);
        Assert.Equal(BlockReason.PermissionDenied, stored.Reason);
        Assert.Equal("Update", stored.ReasonDetail);
        Assert.Equal(new byte[] { 3, 4 }, stored.EncryptedError);
    }

    [Fact]
    public void Query_NewestFirst()
    {
        var first = _repository.Add(TestData.Entry(At(10, 0)));
        var second = _repository.Add(TestData.Entry(At(10, 5)));

        var items = _repository.Query(new HistoryFilter()).Items;

        Assert.Equal(new[] { second, first }, items.Select(item => item.Id));
    }

    [Fact]
    public void Query_FiltersByFromInclusiveAndToExclusive()
    {
        _repository.Add(TestData.Entry(At(10, 0)));
        var middle = _repository.Add(TestData.Entry(At(11, 0)));
        _repository.Add(TestData.Entry(At(12, 0)));

        var page = _repository.Query(new HistoryFilter { From = At(10, 0), To = At(12, 0) });

        Assert.Equal(2, page.TotalCount);
        Assert.Contains(middle, page.Items.Select(item => item.Id));
    }

    [Fact]
    public void Query_FiltersByConnection()
    {
        var target = Guid.NewGuid();
        _repository.Add(TestData.Entry(At(10, 0), connectionId: target));
        _repository.Add(TestData.Entry(At(10, 1), connectionId: Guid.NewGuid()));
        _repository.Add(TestData.Entry(At(10, 2)));

        var page = _repository.Query(new HistoryFilter { ConnectionId = target });

        Assert.Equal(1, page.TotalCount);
        Assert.Equal(target, page.Items.Single().ConnectionId);
    }

    [Fact]
    public void Query_FiltersByClient()
    {
        var target = Guid.NewGuid();
        _repository.Add(TestData.Entry(At(10, 0), clientId: target));
        _repository.Add(TestData.Entry(At(10, 1), clientId: Guid.NewGuid()));

        var page = _repository.Query(new HistoryFilter { ClientId = target });

        Assert.Equal(1, page.TotalCount);
        Assert.Equal(target, page.Items.Single().ClientId);
    }

    [Fact]
    public void Query_FiltersByOutcome()
    {
        _repository.Add(TestData.Entry(At(10, 0), RequestOutcome.Executed));
        _repository.Add(TestData.Entry(At(10, 1), RequestOutcome.Denied));
        _repository.Add(TestData.Entry(At(10, 2), RequestOutcome.Denied));

        var page = _repository.Query(new HistoryFilter { Outcome = RequestOutcome.Denied });

        Assert.Equal(2, page.TotalCount);
        Assert.All(page.Items, item => Assert.Equal(RequestOutcome.Denied, item.Outcome));
    }

    [Fact]
    public void Query_PagingAndTotalCountIgnorePaging()
    {
        for (var minute = 0; minute < 7; minute++)
        {
            _repository.Add(TestData.Entry(At(10, minute), RequestOutcome.Failed));
        }

        var filter = new HistoryFilter { Outcome = RequestOutcome.Failed, Skip = 2, Take = 3 };
        var page = _repository.Query(filter);

        Assert.Equal(7, page.TotalCount);
        Assert.Equal(3, page.Items.Count);
        Assert.Equal(At(10, 4), page.Items[0].Timestamp);
        Assert.Equal(At(10, 2), page.Items[2].Timestamp);
    }

    [Fact]
    public void Query_SkipBeyondEnd_ReturnsEmptyItemsWithTotal()
    {
        _repository.Add(TestData.Entry(At(10, 0)));

        var page = _repository.Query(new HistoryFilter { Skip = 5 });

        Assert.Empty(page.Items);
        Assert.Equal(1, page.TotalCount);
    }

    [Fact]
    public void GetStats_CountsAverageAndHourlyBuckets()
    {
        _repository.Add(TestData.Entry(At(10, 10), RequestOutcome.Executed, durationMs: 999)); // before since
        _repository.Add(TestData.Entry(At(10, 20), RequestOutcome.Executed, durationMs: 100));
        _repository.Add(TestData.Entry(At(10, 50), RequestOutcome.Blocked));
        _repository.Add(TestData.Entry(At(11, 30), RequestOutcome.Executed, durationMs: 300));
        _repository.Add(TestData.Entry(At(13, 0), RequestOutcome.Failed));
        _repository.Add(TestData.Entry(At(13, 10), RequestOutcome.Executed, durationMs: 999)); // after until

        var stats = _repository.GetStats(At(10, 15), At(13, 5));

        Assert.Equal(4, stats.Total);
        Assert.Equal(2, stats.Executed);
        Assert.Equal(1, stats.Blocked);
        Assert.Equal(0, stats.Denied);
        Assert.Equal(1, stats.Failed);
        Assert.Equal(0, stats.Cancelled);
        Assert.Equal(200.0, stats.AverageDurationMs);

        Assert.Equal(
            new[] { At(10, 0), At(11, 0), At(12, 0), At(13, 0) },
            stats.PerHour.Select(bucket => bucket.HourStart));
        Assert.Equal(new[] { 1, 1, 0, 0 }, stats.PerHour.Select(bucket => bucket.Executed));
        Assert.Equal(new[] { 1, 0, 0, 1 }, stats.PerHour.Select(bucket => bucket.NotExecuted));
    }

    [Fact]
    public void GetStats_SlowestAreTheFiveSlowestExecutedOfTheWindow_SlowestFirst()
    {
        _repository.Add(TestData.Entry(At(9, 0), RequestOutcome.Executed, durationMs: 9000)); // before since
        _repository.Add(TestData.Entry(At(10, 0), RequestOutcome.Executed, durationMs: 100));
        _repository.Add(TestData.Entry(At(10, 5), RequestOutcome.Executed, durationMs: 700));
        _repository.Add(TestData.Entry(At(10, 10), RequestOutcome.Executed, durationMs: 300));
        _repository.Add(TestData.Entry(At(10, 15), RequestOutcome.Failed, durationMs: 5000)); // not executed
        _repository.Add(TestData.Entry(At(10, 20), RequestOutcome.Executed, durationMs: 500));
        _repository.Add(TestData.Entry(At(10, 25), RequestOutcome.Executed, durationMs: 200));
        _repository.Add(TestData.Entry(At(10, 30), RequestOutcome.Executed, durationMs: 900));
        _repository.Add(TestData.Entry(At(10, 35), RequestOutcome.Executed)); // no duration
        _repository.Add(TestData.Entry(At(12, 0), RequestOutcome.Executed, durationMs: 8000)); // after until

        var stats = _repository.GetStats(At(10, 0), At(11, 0));

        Assert.Equal(new long?[] { 900, 700, 500, 300, 200 }, stats.SlowestToday.Select(entry => entry.DurationMs));
        Assert.All(stats.SlowestToday, entry =>
        {
            Assert.Equal(RequestOutcome.Executed, entry.Outcome);
            Assert.Null(entry.EncryptedSql);
            Assert.Null(entry.EncryptedError);
        });
    }

    [Fact]
    public void GetStats_BlockedByClientCountsOnlyBlockedOfTheWindow_MostFirst()
    {
        _repository.Add(TestData.Entry(At(10, 0), RequestOutcome.Blocked, clientName: "Alpha"));
        _repository.Add(TestData.Entry(At(10, 5), RequestOutcome.Blocked, clientName: "Beta"));
        _repository.Add(TestData.Entry(At(10, 6), RequestOutcome.Blocked, clientName: "Beta"));
        _repository.Add(TestData.Entry(At(10, 7), RequestOutcome.Blocked, clientName: "Beta"));
        _repository.Add(TestData.Entry(At(10, 8), RequestOutcome.Denied, clientName: "Alpha"));
        _repository.Add(TestData.Entry(At(10, 9), RequestOutcome.Executed, clientName: "Gamma"));
        _repository.Add(TestData.Entry(At(9, 0), RequestOutcome.Blocked, clientName: "Gamma")); // before since
        _repository.Add(TestData.Entry(At(12, 0), RequestOutcome.Blocked, clientName: "Gamma")); // after until

        var stats = _repository.GetStats(At(10, 0), At(11, 0));

        Assert.Equal(
            new[] { ("Beta", 3), ("Alpha", 1) },
            stats.BlockedByClient.Select(pair => (pair.Key, pair.Value)));
    }

    [Fact]
    public void GetStats_ListsAreEmptyWhenNothingMatches()
    {
        _repository.Add(TestData.Entry(At(10, 0), RequestOutcome.Failed));

        var stats = _repository.GetStats(At(10, 0), At(11, 0));

        Assert.Empty(stats.SlowestToday);
        Assert.Empty(stats.BlockedByClient);
    }

    [Fact]
    public void GetStats_NoExecutedRequests_AverageIsZero()
    {
        _repository.Add(TestData.Entry(At(10, 0), RequestOutcome.Blocked));

        var stats = _repository.GetStats(At(10, 0), At(10, 30));

        Assert.Equal(0.0, stats.AverageDurationMs);
        Assert.Equal(0, stats.Executed);
    }

    [Fact]
    public void GetStats_EmptyRange_ReturnsZeroFilledBuckets()
    {
        var stats = _repository.GetStats(At(8, 0), At(10, 59));

        Assert.Equal(0, stats.Total);
        Assert.Equal(3, stats.PerHour.Count);
        Assert.All(stats.PerHour, bucket => Assert.Equal((0, 0), (bucket.Executed, bucket.NotExecuted)));
    }

    [Fact]
    public void GetStats_GapHoursAreZeroFilled()
    {
        _repository.Add(TestData.Entry(At(10, 0)));
        _repository.Add(TestData.Entry(At(14, 0), RequestOutcome.Blocked));

        var stats = _repository.GetStats(At(10, 0), At(14, 30));

        Assert.Equal(5, stats.PerHour.Count);
        Assert.Equal(1, stats.PerHour[0].Executed);
        Assert.Equal((0, 0), (stats.PerHour[1].Executed, stats.PerHour[1].NotExecuted));
        Assert.Equal((0, 0), (stats.PerHour[2].Executed, stats.PerHour[2].NotExecuted));
        Assert.Equal((0, 0), (stats.PerHour[3].Executed, stats.PerHour[3].NotExecuted));
        Assert.Equal((0, 1), (stats.PerHour[4].Executed, stats.PerHour[4].NotExecuted));
    }

    [Fact]
    public void PurgeOlderThan_DeletesOldRowsAndReturnsCount()
    {
        _repository.Add(TestData.Entry(At(10, 0)));
        _repository.Add(TestData.Entry(At(10, 30)));
        _repository.Add(TestData.Entry(At(12, 0)));

        var deleted = _repository.PurgeOlderThan(At(10, 30));

        Assert.Equal(1, deleted);
        Assert.Equal(2, _repository.Query(new HistoryFilter()).TotalCount);
    }

    [Fact]
    public void Clear_RemovesEverything()
    {
        _repository.Add(TestData.Entry(At(10, 0)));
        _repository.Add(TestData.Entry(At(10, 1)));

        _repository.Clear();

        Assert.Equal(0, _repository.Query(new HistoryFilter()).TotalCount);
    }

    [Fact]
    public void ClearEncryptedContent_NullsOnlyEncryptedColumns()
    {
        _repository.Add(TestData.Entry(At(10, 0)) with
        {
            EncryptedSql = [1],
            EncryptedError = [2],
            ReasonDetail = "kept",
            Operations = "Select",
            DurationMs = 5,
        });

        _repository.ClearEncryptedContent();

        var stored = Assert.Single(_repository.Query(new HistoryFilter()).Items);
        Assert.Null(stored.EncryptedSql);
        Assert.Null(stored.EncryptedError);
        Assert.Equal("kept", stored.ReasonDetail);
        Assert.Equal("Select", stored.Operations);
        Assert.Equal(5L, stored.DurationMs);
        Assert.Equal("VENDAS Dev", stored.ConnectionName);
    }
}

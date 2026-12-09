using Doorman.Core;

namespace Doorman.Storage.Tests;

public sealed class SqliteEventLogTests : IDisposable
{
    private readonly TestDatabase _test = new();
    private readonly FixedTimeProvider _clock = new(TestData.Now);
    private readonly SqliteEventLog _log;

    public SqliteEventLogTests()
    {
        _log = new SqliteEventLog(_test.Database, _clock);
    }

    public void Dispose() => _test.Dispose();

    [Fact]
    public void Add_UsesTimeProviderAndRaisesAdded()
    {
        AppEvent? raised = null;
        _log.Added += (_, appEvent) => raised = appEvent;

        _log.Add(AppEventType.ConnectionCreated, "VENDAS Dev");

        Assert.NotNull(raised);
        Assert.Equal(TestData.Now, raised.Timestamp);
        Assert.Equal(AppEventType.ConnectionCreated, raised.Type);
        Assert.Equal("VENDAS Dev", raised.Subject);
        Assert.True(raised.Id > 0);
    }

    [Fact]
    public void Query_ReturnsNewestFirstWithTypeAndSubject()
    {
        _log.Add(AppEventType.Paused);
        _clock.Now = TestData.Now.AddMinutes(1);
        _log.Add(AppEventType.Resumed, null);

        var events = _log.Query(null, null, null, 0, 10);

        Assert.Equal(new[] { AppEventType.Resumed, AppEventType.Paused }, events.Select(item => item.Type));
        Assert.Null(events[0].Subject);
        Assert.Equal(TestData.Now.AddMinutes(1), events[0].Timestamp);
    }

    [Fact]
    public void Query_FiltersByType()
    {
        _log.Add(AppEventType.ClientCreated, "Cursor");
        _log.Add(AppEventType.ClientDeleted, "Cursor");
        _log.Add(AppEventType.ClientCreated, "Claude");

        var events = _log.Query(null, null, AppEventType.ClientCreated, 0, 10);

        Assert.Equal(new[] { "Claude", "Cursor" }, events.Select(item => item.Subject));
    }

    [Fact]
    public void Query_FiltersByDateRange()
    {
        _clock.Now = TestData.Now.AddDays(-2);
        _log.Add(AppEventType.SettingsChanged, "old");
        _clock.Now = TestData.Now;
        _log.Add(AppEventType.SettingsChanged, "new");

        var recent = _log.Query(TestData.Now.AddDays(-1), null, null, 0, 10);
        var before = _log.Query(null, TestData.Now.AddDays(-1), null, 0, 10);

        Assert.Equal(new[] { "new" }, recent.Select(item => item.Subject));
        Assert.Equal(new[] { "old" }, before.Select(item => item.Subject));
    }

    [Fact]
    public void Query_PagesWithSkipAndTake()
    {
        for (var i = 0; i < 5; i++)
        {
            _log.Add(AppEventType.Paused, i.ToString());
        }

        var page = _log.Query(null, null, null, skip: 1, take: 2);

        Assert.Equal(new[] { "3", "2" }, page.Select(item => item.Subject));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}

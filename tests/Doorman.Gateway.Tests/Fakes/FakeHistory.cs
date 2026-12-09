namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>Keeps history entries in memory.</summary>
internal sealed class FakeHistory : IHistoryRepository
{
    private long _lastId;

    public List<HistoryEntry> Entries { get; } = [];

    public event EventHandler<HistoryEntry>? Added
    {
        add { }
        remove { }
    }

    public long Add(HistoryEntry entry)
    {
        var id = ++_lastId;
        Entries.Add(entry with { Id = id });
        return id;
    }

    public HistoryPage Query(HistoryFilter filter) => throw new NotSupportedException();

    public HistoryStats GetStats(DateTimeOffset since, DateTimeOffset until) => throw new NotSupportedException();

    public int PurgeOlderThan(DateTimeOffset cutoff) => throw new NotSupportedException();

    public void Clear() => Entries.Clear();

    public void ClearEncryptedContent() => throw new NotSupportedException();
}

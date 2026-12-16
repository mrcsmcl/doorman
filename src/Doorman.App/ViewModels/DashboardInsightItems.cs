using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One row of "Mais lentas hoje": the connection, who asked and how long it took. Never carries the SQL.</summary>
public sealed class SlowRequestItemViewModel
{
    public SlowRequestItemViewModel(HistoryEntry entry)
    {
        Id = entry.Id;
        ConnectionText = entry.ConnectionName ?? Formatting.Dash;
        DetailText = $"{entry.ClientName}  ·  {entry.Tool}  ·  {Formatting.ShortDateTime(entry.Timestamp)}";
        DurationText = Formatting.Duration(entry.DurationMs);
    }

    public long Id { get; }

    public string ConnectionText { get; }

    public string DetailText { get; }

    public string DurationText { get; }
}

/// <summary>One row of "Bloqueios por cliente": the client and how many of its requests were blocked today.</summary>
public sealed class BlockedClientItemViewModel
{
    public BlockedClientItemViewModel(string clientName, int count)
    {
        ClientText = clientName;
        Count = count;
        CountText = count.ToString("N0", Formatting.Culture);
    }

    public string ClientText { get; }

    public int Count { get; }

    public string CountText { get; }
}

namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>Keeps the logged events in memory, oldest first.</summary>
internal sealed class FakeEventLog : IEventLog
{
    public List<(AppEventType Type, string? Subject)> Events { get; } = [];

    public event EventHandler<AppEvent>? Added
    {
        add { }
        remove { }
    }

    public void Add(AppEventType type, string? subject = null) => Events.Add((type, subject));

    public IReadOnlyList<AppEvent> Query(DateTimeOffset? from, DateTimeOffset? to, AppEventType? type, int skip, int take) =>
        throw new NotSupportedException();
}

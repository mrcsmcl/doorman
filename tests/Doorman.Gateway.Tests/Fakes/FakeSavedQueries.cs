namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>In-memory saved queries.</summary>
internal sealed class FakeSavedQueries : ISavedQueryRepository
{
    private readonly List<SavedQuery> _items = [];

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public IReadOnlyList<SavedQuery> List() =>
        _items.OrderBy(query => query.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public SavedQuery? Get(string name) =>
        _items.FirstOrDefault(query => string.Equals(query.Name, name, StringComparison.OrdinalIgnoreCase));

    public void Save(SavedQuery query)
    {
        _items.RemoveAll(existing => existing.Id == query.Id);
        _items.Add(query);
    }

    public void Delete(Guid id) => _items.RemoveAll(query => query.Id == id);
}

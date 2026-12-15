namespace Doorman.Gateway.Tests.Fakes;

using Doorman.Core;

/// <summary>In-memory connections; records <see cref="TouchLastUsed"/> calls.</summary>
internal sealed class FakeConnectionRepository : IConnectionRepository
{
    private readonly List<ConnectionProfile> _items = [];

    public List<(Guid Id, DateTimeOffset When)> Touches { get; } = [];

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    /// <summary>Adds the profile, replacing the one with the same id.</summary>
    public void Add(ConnectionProfile profile)
    {
        _items.RemoveAll(existing => existing.Id == profile.Id);
        _items.Add(profile);
    }

    public IReadOnlyList<ConnectionProfile> GetAll() =>
        _items.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public ConnectionProfile? GetById(Guid id) => _items.FirstOrDefault(profile => profile.Id == id);

    public ConnectionProfile? GetByName(string name) =>
        _items.FirstOrDefault(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));

    public void Save(ConnectionProfile profile) => throw new NotSupportedException();

    public void Delete(Guid id) => throw new NotSupportedException();

    public void TouchLastUsed(Guid id, DateTimeOffset when) => Touches.Add((id, when));

    public void ClearEncryptedPasswords() => throw new NotSupportedException();
}

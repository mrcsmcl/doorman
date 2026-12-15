using Doorman.Core;

namespace Doorman.Security.Tests;

internal sealed class InMemoryConnectionRepository : IConnectionRepository
{
    private readonly List<ConnectionProfile> _profiles = [];

    public event EventHandler? Changed;

    public IReadOnlyList<ConnectionProfile> GetAll() => _profiles.OrderBy(profile => profile.Name).ToList();

    public ConnectionProfile? GetById(Guid id) => _profiles.FirstOrDefault(profile => profile.Id == id);

    public ConnectionProfile? GetByName(string name) =>
        _profiles.FirstOrDefault(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));

    public void Save(ConnectionProfile profile)
    {
        _profiles.RemoveAll(existing => existing.Id == profile.Id);
        _profiles.Add(profile);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(Guid id) => _profiles.RemoveAll(profile => profile.Id == id);

    public void TouchLastUsed(Guid id, DateTimeOffset when)
    {
    }

    public void ClearEncryptedPasswords()
    {
    }
}

internal sealed class InMemorySavedQueryRepository : ISavedQueryRepository
{
    private readonly List<SavedQuery> _queries = [];

    public event EventHandler? Changed;

    public IReadOnlyList<SavedQuery> List() => _queries.OrderBy(query => query.Name).ToList();

    public SavedQuery? Get(string name) =>
        _queries.FirstOrDefault(query => string.Equals(query.Name, name, StringComparison.OrdinalIgnoreCase));

    public void Save(SavedQuery query)
    {
        _queries.RemoveAll(existing => existing.Id == query.Id);
        _queries.Add(query);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(Guid id) => _queries.RemoveAll(query => query.Id == id);
}

internal sealed class InMemoryClientRepository : IClientRepository
{
    private readonly List<AiClient> _clients = [];

    public event EventHandler? Changed;

    public IReadOnlyList<AiClient> GetAll() => _clients.OrderBy(client => client.Name).ToList();

    public AiClient? GetById(Guid id) => _clients.FirstOrDefault(client => client.Id == id);

    public AiClient? FindByTokenHash(byte[] tokenHash) =>
        _clients.FirstOrDefault(client => client.TokenHash.AsSpan().SequenceEqual(tokenHash));

    public void Save(AiClient client)
    {
        _clients.RemoveAll(existing => existing.Id == client.Id);
        _clients.Add(client);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Delete(Guid id) => _clients.RemoveAll(client => client.Id == id);

    public void TouchLastSeen(Guid id, DateTimeOffset when)
    {
    }
}

internal sealed class InMemorySettingsStore(AppSettings settings) : ISettingsStore
{
    public event EventHandler? Changed;

    public AppSettings Load() => settings;

    public void Save(AppSettings value)
    {
        settings = value;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Keeps every event, to check what was recorded (and that no secret was).</summary>
internal sealed class RecordingEventLog : IEventLog
{
    public event EventHandler<AppEvent>? Added;

    public List<AppEvent> Events { get; } = [];

    public void Add(AppEventType type, string? subject = null)
    {
        var appEvent = new AppEvent(Events.Count + 1, DateTimeOffset.UtcNow, type, subject);
        Events.Add(appEvent);
        Added?.Invoke(this, appEvent);
    }

    public IReadOnlyList<AppEvent> Query(DateTimeOffset? from, DateTimeOffset? to, AppEventType? type, int skip, int take) =>
        Events.AsEnumerable().Reverse().Skip(skip).Take(take).ToList();
}

/// <summary>A real vault that counts how many times something was decrypted.</summary>
internal sealed class CountingVault(IVault inner) : IVault
{
    public int Decryptions { get; private set; }

    public VaultState State => inner.State;

    public bool HasMasterPassword => inner.HasMasterPassword;

    public bool UnlocksWithWindows => inner.UnlocksWithWindows;

    public event EventHandler? StateChanged
    {
        add => inner.StateChanged += value;
        remove => inner.StateChanged -= value;
    }

    public void Initialize(string? masterPassword) => inner.Initialize(masterPassword);

    public bool TryUnlock(string masterPassword) => inner.TryUnlock(masterPassword);

    public bool TryUnlockWithWindows() => inner.TryUnlockWithWindows();

    public bool VerifyMasterPassword(string masterPassword) => inner.VerifyMasterPassword(masterPassword);

    public void Lock() => inner.Lock();

    public bool SetMasterPassword(string? currentPassword, string newPassword) => inner.SetMasterPassword(currentPassword, newPassword);

    public void SetUnlockWithWindows(bool enabled) => inner.SetUnlockWithWindows(enabled);

    public byte[] Encrypt(string plaintext) => inner.Encrypt(plaintext);

    public string Decrypt(byte[] ciphertext)
    {
        Decryptions++;
        return inner.Decrypt(ciphertext);
    }

    public void Erase() => inner.Erase();
}

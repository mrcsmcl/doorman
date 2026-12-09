using Doorman.Core;

namespace Doorman.Security.Tests;

/// <summary>Keeps the key material in memory, like a persistent store would keep it on disk.</summary>
internal sealed class InMemoryVaultKeyStore : IVaultKeyStore
{
    private VaultKeyMaterial? _material;

    /// <summary>The material most recently saved, or null when deleted.</summary>
    public VaultKeyMaterial? Current => _material;

    public VaultKeyMaterial? Load() => _material;

    public void Save(VaultKeyMaterial material) => _material = material;

    public void Delete() => _material = null;
}

using System.Security.Cryptography;
using Doorman.Core;

namespace Doorman.Assistant;

public enum AssistantKeyState
{
    None,
    Saved,

    /// <summary>A key is saved, but for another provider or address: it is not used.</summary>
    ForAnotherAddress,
}

/// <summary>
/// Saves the key encrypted by the vault, tied to the provider and server it was typed for. Nothing here returns the
/// key to the UI.
/// </summary>
public sealed class AssistantKeys(IVault vault, IAssistantStore store)
{
    /// <summary>
    /// Replaces the key. Throws <see cref="AssistantException"/> for an address that is not valid or a key with
    /// characters no key has, and <see cref="VaultLockedException"/> when the vault is locked.
    /// </summary>
    public void Save(AppSettings settings, string key)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(key);
        var endpoint = AssistantEndpoint.TryCreate(settings.AssistantProvider, settings.AssistantAddress)
            ?? throw new AssistantException(AssistantError.InvalidAddress);
        var trimmed = key.Trim();
        if (trimmed.Length == 0 || trimmed.Any(c => c is <= ' ' or > '~'))
        {
            throw new AssistantException(AssistantError.InvalidKey);
        }

        store.SaveEncryptedKey(new AssistantKey(endpoint.Provider, endpoint.Origin, trimmed).Encrypt(vault));
    }

    public void Remove() => store.SaveEncryptedKey(null);

    /// <summary>With the vault locked, any saved key is <see cref="AssistantKeyState.Saved"/>.</summary>
    public AssistantKeyState GetState(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (store.LoadEncryptedKey() is null)
        {
            return AssistantKeyState.None;
        }

        if (vault.State != VaultState.Unlocked)
        {
            return AssistantKeyState.Saved;
        }

        return Load() is not { } saved ? AssistantKeyState.None
            : AssistantEndpoint.TryCreate(settings.AssistantProvider, settings.AssistantAddress) is { } endpoint && Matches(saved, endpoint)
                ? AssistantKeyState.Saved
                : AssistantKeyState.ForAnotherAddress;
    }

    /// <summary>
    /// The key for this server, or null when it is local and needs none. Throws <see cref="AssistantException"/> when
    /// a needed key is missing or belongs to another server.
    /// </summary>
    internal string? Resolve(AssistantEndpoint endpoint)
    {
        var saved = Load();
        if (saved is not null && Matches(saved, endpoint))
        {
            return saved.Key;
        }

        if (endpoint is { IsLocal: true, Provider: AssistantProvider.OpenAiCompatible })
        {
            return null;
        }

        throw new AssistantException(saved is null ? AssistantError.KeyMissing : AssistantError.KeyForAnotherAddress);
    }

    /// <summary>The key itself, only to keep it out of the text that is sent. Null when there is none.</summary>
    internal string? Peek() => Load()?.Key;

    private static bool Matches(AssistantKey saved, AssistantEndpoint endpoint) =>
        saved.Provider == endpoint.Provider && saved.Origin == endpoint.Origin;

    private AssistantKey? Load()
    {
        if (store.LoadEncryptedKey() is not { } encrypted)
        {
            return null;
        }

        try
        {
            return AssistantKey.Decrypt(vault, encrypted);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

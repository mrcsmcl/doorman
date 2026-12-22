using System.Security.Cryptography;
using System.Text.Json;

namespace Doorman.Core;

/// <summary>API spoken by the AI assistant's provider.</summary>
public enum AssistantProvider
{
    Anthropic,

    /// <summary>The OpenAI chat completions API: OpenAI, Azure, Ollama, LM Studio...</summary>
    OpenAiCompatible,
}

/// <summary>
/// Key of the AI assistant with the server it was typed for, so that a changed address (by hand or by a restored
/// file) never receives it. Plain text, in memory only: <see cref="ToString"/> leaves the key out.
/// </summary>
/// <param name="Provider">Provider chosen when the key was saved.</param>
/// <param name="Origin">Scheme, host and port of the address when the key was saved.</param>
/// <param name="Key">The key itself.</param>
public sealed record AssistantKey(AssistantProvider Provider, string Origin, string Key)
{
    /// <summary>Encrypts everything with the vault. Throws <see cref="VaultLockedException"/> when it is locked.</summary>
    public byte[] Encrypt(IVault vault)
    {
        ArgumentNullException.ThrowIfNull(vault);
        return vault.Encrypt(JsonSerializer.Serialize(this));
    }

    /// <summary>Throws <see cref="CryptographicException"/> for data that is not a key of this vault.</summary>
    public static AssistantKey Decrypt(IVault vault, byte[] ciphertext)
    {
        ArgumentNullException.ThrowIfNull(vault);
        try
        {
            return JsonSerializer.Deserialize<AssistantKey>(vault.Decrypt(ciphertext))
                ?? throw new CryptographicException("The assistant key is empty.");
        }
        catch (JsonException)
        {
            // Without the inner exception: its message can quote the content.
            throw new CryptographicException("The assistant key is damaged.");
        }
    }

    public override string ToString() => $"AssistantKey {{ {Provider}, {Origin} }}";
}

/// <summary>Local state of the AI assistant that is not a setting: the encrypted key and the calls of the day.</summary>
public interface IAssistantStore
{
    /// <summary>Result of <see cref="AssistantKey.Encrypt"/>, or null when no key is saved.</summary>
    byte[]? LoadEncryptedKey();

    /// <summary>Null removes the key.</summary>
    void SaveEncryptedKey(byte[]? encryptedKey);

    /// <summary>Calls counted on <paramref name="day"/>.</summary>
    int GetCallCount(DateOnly day);

    /// <summary>Counts one call on <paramref name="day"/> and returns true, or changes nothing and returns false at the limit.</summary>
    bool TryCountCall(DateOnly day, int limit);
}

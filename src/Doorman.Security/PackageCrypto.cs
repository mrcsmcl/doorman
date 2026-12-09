using System.Security.Cryptography;
using System.Text;

namespace Doorman.Security;

/// <summary>
/// AES-256-GCM and PBKDF2 helpers for ".doorman" files (docs/PLAN.md section 19). Same choices and layout
/// as the vault: [version 1 byte][nonce 12][ciphertext][tag 16]. Keys are derived per file and must be
/// zeroed by the caller.
/// </summary>
internal static class PackageCrypto
{
    internal const int KeySize = 32;
    internal const int SaltSize = 16;

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const byte FormatVersion = 0x01;
    private const int MinimumBlobSize = 1 + NonceSize + TagSize;

    /// <summary>PBKDF2-SHA256 of the UTF-8 file password. The caller zeroes the returned key.</summary>
    internal static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt, int iterations)
    {
        byte[] passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, iterations, HashAlgorithmName.SHA256, KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    /// <summary>Encrypts with AES-256-GCM into [version][nonce][ciphertext][tag].</summary>
    internal static byte[] Seal(byte[] key, ReadOnlySpan<byte> plaintext)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] blob = new byte[1 + NonceSize + plaintext.Length + TagSize];
        blob[0] = FormatVersion;
        nonce.CopyTo(blob, 1);

        int cipherOffset = 1 + NonceSize;
        int tagOffset = cipherOffset + plaintext.Length;
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, blob.AsSpan(cipherOffset, plaintext.Length), blob.AsSpan(tagOffset, TagSize));
        return blob;
    }

    /// <summary>
    /// Decrypts a blob produced by <see cref="Seal"/>. Throws <see cref="CryptographicException"/> when the key
    /// is wrong, the blob is too short, the version is unknown or the data was altered. The caller zeroes the result.
    /// </summary>
    internal static byte[] Open(byte[] key, byte[] blob)
    {
        if (blob.Length < MinimumBlobSize)
        {
            throw new CryptographicException("The encrypted data is too short.");
        }

        if (blob[0] != FormatVersion)
        {
            throw new CryptographicException("Unsupported encrypted data version.");
        }

        int cipherLength = blob.Length - MinimumBlobSize;
        byte[] plaintext = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(
                blob.AsSpan(1, NonceSize),
                blob.AsSpan(1 + NonceSize, cipherLength),
                blob.AsSpan(1 + NonceSize + cipherLength, TagSize),
                plaintext);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }
}

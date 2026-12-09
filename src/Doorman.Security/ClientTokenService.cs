using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Doorman.Core;

namespace Doorman.Security;

/// <summary>
/// Creates AI client tokens (docs/PLAN.md section 5): "dmn_" followed by 32 random bytes in base64url
/// without padding (47 characters), its SHA-256 hash, and its first 8 characters for display.
/// </summary>
public sealed class ClientTokenService : IClientTokenService
{
    private const string TokenPrefixText = "dmn_";
    private const int SecretSize = 32;
    private const int DisplayPrefixLength = 8;

    /// <inheritdoc />
    public GeneratedToken Generate()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(SecretSize);
        string token;
        try
        {
            token = TokenPrefixText + Base64Url.EncodeToString(secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }

        return new GeneratedToken(token, Hash(token), token[..DisplayPrefixLength]);
    }

    /// <inheritdoc />
    public byte[] Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }
}

namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>
/// Which database user a request runs as. A request that only reads (every statement a plain SELECT, the same test
/// that makes the provider use a read-only transaction) always runs as the main user. Anything else (INSERT, UPDATE,
/// DELETE, MERGE, DDL, code, locking reads, mixed batches) runs as the write user of the connection when it has one,
/// and as the main user otherwise, as before. The result is the profile handed to the provider: providers never read
/// <see cref="ConnectionProfile.WriteUsername"/> or <see cref="ConnectionProfile.EncryptedWritePassword"/>.
/// </summary>
public static class ConnectionCredentials
{
    /// <summary>True when the connection has a user for writes.</summary>
    public static bool HasWriteUser(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return !string.IsNullOrWhiteSpace(profile.WriteUsername);
    }

    /// <summary>The main user, with the write user's fields removed.</summary>
    public static ConnectionProfile ForReads(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.WriteUsername is null && profile.EncryptedWritePassword is null
            ? profile
            : profile with { WriteUsername = null, EncryptedWritePassword = null };
    }

    /// <summary>
    /// The write user as a plain user and password login (never the wallet nor the Windows login of the main user),
    /// or the main user when the connection has no write user.
    /// </summary>
    public static ConnectionProfile ForWrites(ConnectionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!HasWriteUser(profile))
        {
            return ForReads(profile);
        }

        return profile with
        {
            Username = profile.WriteUsername!.Trim(),
            EncryptedPassword = profile.EncryptedWritePassword,
            UseWallet = false,
            UseWindowsAuthentication = false,
            WriteUsername = null,
            EncryptedWritePassword = null,
        };
    }

    /// <summary><see cref="ForReads"/> for a read-only request, <see cref="ForWrites"/> for anything else.</summary>
    public static ConnectionProfile For(ConnectionProfile profile, bool readOnly) =>
        readOnly ? ForReads(profile) : ForWrites(profile);
}

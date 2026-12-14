using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>Outcome of a database check. Exactly one of Value or Error is meaningful.</summary>
internal sealed record CheckOutcome<T>(T? Value, string? Error, bool TimedOut);

/// <summary>
/// Runs the database checks behind the Conexões editor and the Permissões screen ("Testar conexão",
/// "Verificar privilégios"). Every call is limited to 30 seconds and never runs on the UI thread.
/// </summary>
internal sealed class ConnectionChecker
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly IDatabaseProviderFactory _providers;
    private readonly IVault _vault;

    public ConnectionChecker(IDatabaseProviderFactory providers, IVault vault)
    {
        _providers = providers;
        _vault = vault;
    }

    /// <summary>The typed password when there is one, otherwise the saved one decrypted. Null for Windows authentication.</summary>
    public string? ResolvePassword(ConnectionProfile profile, string? typed)
    {
        // A wallet connection never has a stored password: nothing is decrypted.
        if (profile.UseWindowsAuthentication || profile.UseWallet)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(typed))
        {
            return typed;
        }

        return profile.EncryptedPassword is null ? null : _vault.Decrypt(profile.EncryptedPassword);
    }

    /// <summary>
    /// Opens and closes a connection. <paramref name="cancellationToken"/> (leaving the screen) is rethrown as
    /// <see cref="OperationCanceledException"/>; only the 30-second limit counts as timed out.
    /// </summary>
    public Task<CheckOutcome<string>> TestAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken = default) =>
        RunAsync(profile, ct => _providers.Get(profile.Kind).TestConnectionAsync(profile, password, ct), cancellationToken);

    public Task<CheckOutcome<PrivilegeReport>> PrivilegesAsync(ConnectionProfile profile, string? password) =>
        RunAsync(profile, ct => _providers.Get(profile.Kind).CheckPrivilegesAsync(profile, password, ct));

    private static async Task<CheckOutcome<T>> RunAsync<T>(
        ConnectionProfile profile, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellation.CancelAfter(Limit);
        try
        {
            return new CheckOutcome<T>(await action(cancellation.Token), null, false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up (the screen was left): not a failure of the connection.
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new CheckOutcome<T>(default, Loc.Get("Connections", "TimedOut"), true);
        }
        catch (Exception ex)
        {
            // ORA-12154: the alias is in no tnsnames.ora the provider searched; the raw driver text does not say that.
            return new CheckOutcome<T>(default, MapError(profile, ex), false);
        }
    }

    /// <summary>Short pt-BR text for the errors we can explain; anything else keeps the driver message.</summary>
    internal static string MapError(ConnectionProfile profile, Exception ex)
    {
        var text = ex.Message;
        if (text.Contains("ORA-12154", StringComparison.Ordinal))
        {
            return Loc.Get("Connections", "TnsAliasNotFound");
        }

        // With User Id=/ the wallet is the only credential: a missing entry shows up as ORA-01017 or ORA-01005.
        if (profile.UseWallet
            && (text.Contains("ORA-01017", StringComparison.Ordinal) || text.Contains("ORA-01005", StringComparison.Ordinal)))
        {
            return Loc.Get("Connections", "WalletUserNotFound");
        }

        // A wallet connection that fails before the driver is called (alias not found, not an alias): the
        // provider message has no paths, but it is English, so show the localized one.
        if (profile.UseWallet && ex is InvalidOperationException)
        {
            return Loc.Get("Connections", "WalletAliasRequired");
        }

        return text;
    }
}

using Doorman.Core;

namespace Doorman.Security.Tests;

/// <summary>Re-authentication before a password leaves the vault in plain text.</summary>
public sealed class PlaintextAccessGuardTests
{
    private const int TestIterations = 1000;
    private const string MasterPassword = "senha-mestra-forte";
    private const string Word = "SENHAS";

    [Fact]
    public void With_a_master_password_only_the_right_one_opens()
    {
        var guard = new PlaintextAccessGuard(VaultWith(MasterPassword));

        Assert.True(guard.RequiresMasterPassword);
        Assert.Null(guard.WithMasterPassword("senha-errada"));
        Assert.Null(guard.WithMasterPassword(""));
        Assert.NotNull(guard.WithMasterPassword(MasterPassword));
    }

    [Fact]
    public void With_a_master_password_a_confirmation_is_not_enough()
    {
        var guard = new PlaintextAccessGuard(VaultWith(MasterPassword));

        Assert.Null(guard.WithConfirmation(true));
        Assert.Null(guard.WithTypedConfirmation(Word, Word));
    }

    [Fact]
    public void The_master_password_is_checked_even_with_the_vault_locked_and_leaves_it_as_it_was()
    {
        var vault = VaultWith(MasterPassword);
        vault.Lock();
        var guard = new PlaintextAccessGuard(vault);

        Assert.NotNull(guard.WithMasterPassword(MasterPassword));
        Assert.Equal(VaultState.Locked, vault.State);
    }

    [Fact]
    public void Without_a_master_password_the_typed_word_must_match_exactly()
    {
        var guard = new PlaintextAccessGuard(VaultWith(null));

        Assert.False(guard.RequiresMasterPassword);
        Assert.Null(guard.WithMasterPassword("qualquer-coisa"));
        Assert.Null(guard.WithTypedConfirmation("senhas", Word));
        Assert.Null(guard.WithTypedConfirmation("", Word));
        Assert.NotNull(guard.WithTypedConfirmation(Word, Word));
        Assert.NotNull(guard.WithTypedConfirmation($"  {Word} ", Word));
    }

    [Fact]
    public void Without_a_master_password_a_simple_yes_opens_and_a_no_does_not()
    {
        var guard = new PlaintextAccessGuard(VaultWith(null));

        Assert.Null(guard.WithConfirmation(false));
        Assert.NotNull(guard.WithConfirmation(true));
    }

    [Fact]
    public void A_grant_opens_one_operation_only()
    {
        var grant = new PlaintextAccessGuard(VaultWith(null)).WithConfirmation(true)!;

        Assert.True(grant.TryUse());
        Assert.False(grant.TryUse());
    }

    private static Vault VaultWith(string? masterPassword)
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize(masterPassword);
        return vault;
    }
}

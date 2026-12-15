using Doorman.Core;
using Microsoft.Extensions.Time.Testing;

namespace Doorman.Security.Tests;

/// <summary>"Copiar senha": what reaches the clipboard and the event log, and the clear after 30 seconds.</summary>
public sealed class PasswordClipboardTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeClipboard _clipboard = new();
    private readonly RecordingEventLog _events = new();
    private readonly Vault _vault = JsonExportServiceTests.UnlockedVault();
    private readonly PasswordClipboard _copier;

    public PasswordClipboardTests()
    {
        _copier = new PasswordClipboard(_clipboard, _vault, _events, _time);
    }

    public void Dispose() => _copier.Dispose();

    [Fact]
    public async Task The_password_goes_to_the_clipboard_only_and_the_event_has_just_the_name()
    {
        var copied = await _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), Grant());

        Assert.True(copied);
        Assert.Equal("senha-leitura", _clipboard.Text);
        Assert.Equal(1, _clipboard.SecretWrites);
        var appEvent = Assert.Single(_events.Events);
        Assert.Equal(AppEventType.PasswordCopied, appEvent.Type);
        Assert.Equal("VENDAS_DEV", appEvent.Subject);
    }

    [Fact]
    public async Task The_clipboard_is_cleared_after_30_seconds_when_it_still_holds_the_password()
    {
        await _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), Grant());

        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.False(_copier.PendingClear.IsCompleted);
        Assert.Equal("senha-leitura", _clipboard.Text);

        _time.Advance(TimeSpan.FromSeconds(1));
        await _copier.PendingClear;
        Assert.Null(_clipboard.Text);
    }

    [Fact]
    public async Task Something_else_copied_in_the_meantime_is_left_alone()
    {
        await _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), Grant());
        _clipboard.Text = "texto do usuário";

        _time.Advance(PasswordClipboard.ClearAfter);
        await _copier.PendingClear;

        Assert.Equal("texto do usuário", _clipboard.Text);
        Assert.Equal(0, _clipboard.Clears);
    }

    [Fact]
    public async Task A_clipboard_held_by_another_program_is_checked_again()
    {
        await _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), Grant());
        _clipboard.BusyReads = 1;

        await AdvanceUntilDoneAsync();

        Assert.Null(_clipboard.Text);
        Assert.Equal(2, _clipboard.Reads);
    }

    [Fact]
    public async Task A_new_copy_restarts_the_30_seconds()
    {
        await _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), Grant());
        _time.Advance(TimeSpan.FromSeconds(20));
        await _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), Grant());

        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal("senha-leitura", _clipboard.Text);

        _time.Advance(TimeSpan.FromSeconds(10));
        await _copier.PendingClear;
        Assert.Null(_clipboard.Text);
    }

    [Fact]
    public async Task A_used_grant_does_not_copy_again()
    {
        var grant = Grant();
        await _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), grant);
        _clipboard.Text = null;

        await Assert.ThrowsAsync<PlaintextAccessDeniedException>(() => _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), grant));
        Assert.Null(_clipboard.Text);
        Assert.Single(_events.Events);
    }

    [Fact]
    public async Task Wallet_windows_login_and_no_password_have_nothing_to_copy()
    {
        var wallet = Profile("ESTOQUE_HML", "x") with { UseWallet = true };
        var windows = Profile("CLIENTES", "x") with { Kind = DatabaseKind.SqlServer, UseWindowsAuthentication = true };
        var empty = new ConnectionProfile { Name = "VAZIA", DataSource = "db.local" };
        var grant = Grant();

        Assert.False(PasswordClipboard.CanCopy(wallet));
        Assert.False(PasswordClipboard.CanCopy(windows));
        Assert.False(PasswordClipboard.CanCopy(empty));
        Assert.False(await _copier.CopyAsync(wallet, grant));
        Assert.False(await _copier.CopyAsync(windows, grant));
        Assert.False(await _copier.CopyAsync(empty, grant));
        Assert.Null(_clipboard.Text);
        Assert.Empty(_events.Events);
        Assert.True(grant.TryUse());
    }

    [Fact]
    public async Task A_clipboard_that_refuses_records_nothing()
    {
        _clipboard.Refuse = true;

        var copied = await _copier.CopyAsync(Profile("VENDAS_DEV", "senha-leitura"), Grant());

        Assert.False(copied);
        Assert.Empty(_events.Events);
        Assert.True(_copier.PendingClear.IsCompleted);
    }

    [Fact]
    public async Task The_write_password_is_copied_on_its_own_and_the_event_names_its_user()
    {
        var profile = Profile("VENDAS_DEV", "senha-leitura") with
        {
            WriteUsername = "IA_ESCRITA",
            EncryptedWritePassword = _vault.Encrypt("senha-escrita"),
        };

        Assert.True(PasswordClipboard.CanCopy(profile));
        Assert.True(PasswordClipboard.CanCopyWrite(profile));
        Assert.True(await _copier.CopyWriteAsync(profile, Grant()));
        Assert.Equal("senha-escrita", _clipboard.Text);
        Assert.True(await _copier.CopyAsync(profile, Grant()));
        Assert.Equal("senha-leitura", _clipboard.Text);

        Assert.Equal(["VENDAS_DEV (IA_ESCRITA)", "VENDAS_DEV"], _events.Events.Select(e => e.Subject));
        Assert.All(_events.Events, e => Assert.Equal(AppEventType.PasswordCopied, e.Type));
        Assert.All(_events.Events, e => Assert.DoesNotContain("senha", e.Subject, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_write_password_can_be_copied_even_when_the_main_user_has_none()
    {
        var wallet = new ConnectionProfile
        {
            Name = "ESTOQUE_HML",
            DataSource = "ESTOQUE_HML",
            UseWallet = true,
            WriteUsername = "IA_ESCRITA",
            EncryptedWritePassword = _vault.Encrypt("senha-escrita"),
        };
        var windows = wallet with { Kind = DatabaseKind.SqlServer, UseWallet = false, UseWindowsAuthentication = true };

        Assert.False(PasswordClipboard.CanCopy(wallet));
        Assert.True(PasswordClipboard.CanCopyWrite(wallet));
        Assert.True(PasswordClipboard.CanCopyWrite(windows));
        Assert.True(await _copier.CopyWriteAsync(windows, Grant()));
        Assert.Equal("senha-escrita", _clipboard.Text);
    }

    [Fact]
    public async Task Without_a_write_user_or_its_password_there_is_no_write_password_to_copy()
    {
        var noUser = Profile("VENDAS_DEV", "senha-leitura") with { EncryptedWritePassword = _vault.Encrypt("x") };
        var noPassword = Profile("VENDAS_DEV", "senha-leitura") with { WriteUsername = "IA_ESCRITA" };
        var grant = Grant();

        Assert.False(PasswordClipboard.CanCopyWrite(noUser));
        Assert.False(PasswordClipboard.CanCopyWrite(noPassword));
        Assert.False(await _copier.CopyWriteAsync(noUser, grant));
        Assert.False(await _copier.CopyWriteAsync(noPassword, grant));
        Assert.Null(_clipboard.Text);
        Assert.Empty(_events.Events);
        Assert.True(grant.TryUse());
    }

    /// <summary>Moves the clock a second at a time until the pending clear finished (or a minute passed).</summary>
    private async Task AdvanceUntilDoneAsync()
    {
        for (var second = 0; second < 60 && !_copier.PendingClear.IsCompleted; second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }

        await _copier.PendingClear;
    }

    /// <summary>A grant from a vault without master password (a simple yes), as "Copiar senha" gets it there.</summary>
    private static PlaintextGrant Grant()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: 1000);
        vault.Initialize(null);
        return new PlaintextAccessGuard(vault).WithConfirmation(true)!;
    }

    private ConnectionProfile Profile(string name, string password) =>
        new() { Name = name, DataSource = "db.local:1521/svc", EncryptedPassword = _vault.Encrypt(password) };

    private sealed class FakeClipboard : ISecretClipboard
    {
        public string? Text { get; set; }

        public bool Refuse { get; set; }

        public int SecretWrites { get; private set; }

        public int Clears { get; private set; }

        public int Reads { get; private set; }

        /// <summary>How many next reads fail as if another program held the clipboard.</summary>
        public int BusyReads { get; set; }

        public Task<bool> SetSecretTextAsync(string text)
        {
            if (Refuse)
            {
                return Task.FromResult(false);
            }

            SecretWrites++;
            Text = text;
            return Task.FromResult(true);
        }

        public Task<string?> GetTextAsync()
        {
            Reads++;
            if (BusyReads > 0)
            {
                BusyReads--;
                return Task.FromResult<string?>(null);
            }

            return Task.FromResult(Text);
        }

        public Task ClearAsync()
        {
            Clears++;
            Text = null;
            return Task.CompletedTask;
        }
    }
}

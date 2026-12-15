namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;
using Microsoft.Extensions.Time.Testing;

/// <summary><see cref="GrantKeeper"/>: grants end on lock, pause and exit, are refused meanwhile, and are logged without SQL.</summary>
public sealed class GrantKeeperTests
{
    private static readonly DateTimeOffset Now = GatewayFixture.Start;
    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    private sealed class Setup
    {
        public FakeTimeProvider Time { get; } = new(Now);

        public FakeVault Vault { get; } = new();

        public GatewayControl Control { get; } = new();

        public FakeEventLog Events { get; } = new();

        public ClientContext Client { get; } = GatewayFixture.NewClient();

        public ApprovalBroker Broker { get; private set; } = null!;

        public GrantKeeper Keeper { get; private set; } = null!;

        public static Setup Started()
        {
            var setup = new Setup();
            setup.Broker = new ApprovalBroker(setup.Time);
            setup.Keeper = new GrantKeeper(setup.Broker, setup.Vault, setup.Control, setup.Events);
            setup.Keeper.Start();
            return setup;
        }

        public ApprovalRequest NewRequest(string table = "CLIENTES")
        {
            var statement = Analyses.Statement(StatementKind.Update, $"UPDATE {table} SET SEGREDO = 'x'", objects: table);
            return new ApprovalRequest
            {
                RequestedAt = Now,
                ExpiresAt = Time.GetUtcNow().AddMinutes(2),
                Client = Client,
                ConnectionName = "VENDAS_DEV",
                Sql = statement.Text,
                Operations = [StatementKind.Update],
                Permissions = [SqlPermission.Update],
                Statements = [statement],
            };
        }

        /// <summary>Opens a request and answers it with "Aprovar e liberar parecidas".</summary>
        public async Task<bool> ApproveWithGrant(ApprovalRequest request)
        {
            var pending = Broker.RequestAsync(request, default);
            var resolved = Keeper.ApproveWithGrant(request, TenMinutes);
            Assert.Equal(ApprovalDecision.Approved, await pending);
            return resolved;
        }
    }

    [Fact]
    public async Task Approve_with_grant_creates_the_grant_and_logs_it_without_sql()
    {
        var setup = Setup.Started();
        var request = setup.NewRequest();

        Assert.True(await setup.ApproveWithGrant(request));

        Assert.NotNull(setup.Broker.FindGrant(setup.NewRequest()));
        Assert.Equal(
            [(AppEventType.ApprovalGranted, "VENDAS_DEV"), (AppEventType.GrantCreated, "VENDAS_DEV")],
            setup.Events.Events);
        Assert.DoesNotContain(setup.Events.Events, logged => logged.Subject?.Contains("SEGREDO", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Approve_with_grant_is_false_when_the_request_is_not_pending()
    {
        var setup = Setup.Started();

        Assert.False(setup.Keeper.ApproveWithGrant(setup.NewRequest(), TenMinutes));
        Assert.Empty(setup.Broker.Grants);
        Assert.Empty(setup.Events.Events);
    }

    [Fact]
    public async Task Locking_the_vault_ends_every_grant()
    {
        var setup = Setup.Started();
        await setup.ApproveWithGrant(setup.NewRequest());
        await setup.ApproveWithGrant(setup.NewRequest("PEDIDOS"));
        setup.Events.Events.Clear();

        setup.Vault.Lock();

        Assert.Empty(setup.Broker.Grants);
        Assert.Null(setup.Broker.FindGrant(setup.NewRequest()));
        Assert.Equal(
            [(AppEventType.GrantRevoked, "VENDAS_DEV"), (AppEventType.GrantRevoked, "VENDAS_DEV")],
            setup.Events.Events);

        // Unlocking does not bring them back.
        setup.Vault.State = VaultState.Unlocked;
        Assert.Null(setup.Broker.FindGrant(setup.NewRequest()));
    }

    [Fact]
    public async Task Erasing_the_vault_ends_every_grant()
    {
        var setup = Setup.Started();
        await setup.ApproveWithGrant(setup.NewRequest());

        setup.Vault.State = VaultState.NotInitialized;

        Assert.Empty(setup.Broker.Grants);
    }

    [Fact]
    public async Task Pausing_ends_every_grant_and_resuming_does_not_bring_them_back()
    {
        var setup = Setup.Started();
        await setup.ApproveWithGrant(setup.NewRequest());

        setup.Control.Pause();
        Assert.Empty(setup.Broker.Grants);

        setup.Control.Resume();
        Assert.Null(setup.Broker.FindGrant(setup.NewRequest()));
        Assert.Contains((AppEventType.GrantRevoked, "VENDAS_DEV"), setup.Events.Events);
    }

    [Fact]
    public async Task While_paused_or_locked_the_request_is_approved_without_a_grant()
    {
        var setup = Setup.Started();
        setup.Control.Pause();

        Assert.True(await setup.ApproveWithGrant(setup.NewRequest()));
        Assert.Empty(setup.Broker.Grants);

        setup.Control.Resume();
        setup.Vault.Lock();
        Assert.True(await setup.ApproveWithGrant(setup.NewRequest()));
        Assert.Empty(setup.Broker.Grants);

        Assert.Equal(
            [(AppEventType.ApprovalGranted, "VENDAS_DEV"), (AppEventType.ApprovalGranted, "VENDAS_DEV")],
            setup.Events.Events);
    }

    [Fact]
    public async Task Revoke_ends_one_grant_and_logs_it()
    {
        var setup = Setup.Started();
        await setup.ApproveWithGrant(setup.NewRequest());
        await setup.ApproveWithGrant(setup.NewRequest("PEDIDOS"));
        setup.Events.Events.Clear();
        var grant = setup.Broker.FindGrant(setup.NewRequest())!;

        Assert.True(setup.Keeper.Revoke(grant.Id));
        Assert.False(setup.Keeper.Revoke(grant.Id));

        Assert.Single(setup.Broker.Grants);
        Assert.Equal([(AppEventType.GrantRevoked, "VENDAS_DEV")], setup.Events.Events);
    }

    [Fact]
    public async Task Revoke_all_on_exit_ends_and_logs_every_active_grant_but_not_expired_ones()
    {
        var setup = Setup.Started();
        await setup.ApproveWithGrant(setup.NewRequest());
        setup.Time.Advance(TimeSpan.FromMinutes(5));
        await setup.ApproveWithGrant(setup.NewRequest("PEDIDOS"));
        setup.Time.Advance(TimeSpan.FromMinutes(6));
        setup.Events.Events.Clear();

        setup.Keeper.RevokeAll();

        Assert.Empty(setup.Broker.Grants);
        Assert.Equal([(AppEventType.GrantRevoked, "VENDAS_DEV")], setup.Events.Events);
    }

    [Fact]
    public async Task Start_while_locked_ends_existing_grants_and_dispose_stops_watching()
    {
        var setup = new Setup();
        var broker = new ApprovalBroker(setup.Time);
        var keeper = new GrantKeeper(broker, setup.Vault, setup.Control, setup.Events);
        var request = setup.NewRequest();
        var pending = broker.RequestAsync(request, default);
        broker.Resolve(request.Id, approved: true, TenMinutes);
        await pending;

        setup.Vault.State = VaultState.Locked;
        Assert.Single(broker.Grants);

        keeper.Start();
        Assert.Empty(broker.Grants);

        setup.Vault.State = VaultState.Unlocked;
        keeper.Dispose();
        var again = setup.NewRequest();
        pending = broker.RequestAsync(again, default);
        broker.Resolve(again.Id, approved: true, TenMinutes);
        await pending;
        setup.Control.Pause();

        Assert.Single(broker.Grants);
    }
}

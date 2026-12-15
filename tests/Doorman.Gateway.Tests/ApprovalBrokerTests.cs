namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;
using Microsoft.Extensions.Time.Testing;

/// <summary>Events, ordering, decisions and grants of <see cref="ApprovalBroker"/>.</summary>
public sealed class ApprovalBrokerTests
{
    private static readonly DateTimeOffset Now = GatewayFixture.Start;

    [Fact]
    public async Task Request_raises_requested_then_pending_changed_and_resolves_approved()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var events = new List<string>();
        broker.Requested += (_, _) => events.Add("requested");
        broker.PendingChanged += (_, _) => events.Add("pending");
        var request = NewRequest(Now.AddMinutes(2));

        var pending = broker.RequestAsync(request, default);
        Assert.Equal(new[] { "requested", "pending" }, events);
        Assert.Equal(request.Id, Assert.Single(broker.Pending).Id);

        Assert.True(broker.Resolve(request.Id, approved: true));
        Assert.Equal(ApprovalDecision.Approved, await pending);
        Assert.Empty(broker.Pending);
        Assert.Equal(new[] { "requested", "pending", "pending" }, events);
    }

    [Fact]
    public async Task Denied_resolution_returns_denied()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var request = NewRequest(Now.AddMinutes(2));

        var pending = broker.RequestAsync(request, default);
        broker.Resolve(request.Id, approved: false);

        Assert.Equal(ApprovalDecision.Denied, await pending);
    }

    [Fact]
    public async Task Pending_is_oldest_first()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var first = NewRequest(Now.AddMinutes(2));
        var second = NewRequest(Now.AddMinutes(2));
        var third = NewRequest(Now.AddMinutes(2));

        var tasks = new[]
        {
            broker.RequestAsync(first, default),
            broker.RequestAsync(second, default),
            broker.RequestAsync(third, default),
        };

        Assert.Equal(new[] { first.Id, second.Id, third.Id }, broker.Pending.Select(request => request.Id));

        broker.Resolve(second.Id, approved: true);
        await tasks[1];
        Assert.Equal(new[] { first.Id, third.Id }, broker.Pending.Select(request => request.Id));

        broker.Resolve(first.Id, approved: false);
        broker.Resolve(third.Id, approved: false);
        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Resolve_returns_false_when_not_pending_or_already_resolved()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var request = NewRequest(Now.AddMinutes(2));

        Assert.False(broker.Resolve(Guid.NewGuid(), approved: true));

        var pending = broker.RequestAsync(request, default);
        Assert.True(broker.Resolve(request.Id, approved: true));
        Assert.False(broker.Resolve(request.Id, approved: false));
        Assert.Equal(ApprovalDecision.Approved, await pending);
        Assert.False(broker.Resolve(request.Id, approved: true));
    }

    [Fact]
    public async Task Request_expires_when_the_fake_clock_passes_expires_at()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var request = NewRequest(Now.AddSeconds(30));
        var changes = 0;
        broker.PendingChanged += (_, _) => changes++;

        var pending = broker.RequestAsync(request, default);
        time.Advance(TimeSpan.FromSeconds(31));

        Assert.Equal(ApprovalDecision.Expired, await pending);
        Assert.Empty(broker.Pending);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Request_already_past_its_expiry_is_expired_at_once()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);

        var decision = await broker.RequestAsync(NewRequest(Now.AddSeconds(-1)), default);

        Assert.Equal(ApprovalDecision.Expired, decision);
        Assert.Empty(broker.Pending);
    }

    [Fact]
    public async Task Cancelled_token_resolves_as_cancelled_and_removes_the_request()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        using var cts = new CancellationTokenSource();
        var request = NewRequest(Now.AddMinutes(2));

        var pending = broker.RequestAsync(request, cts.Token);
        cts.Cancel();

        Assert.Equal(ApprovalDecision.Cancelled, await pending);
        Assert.Empty(broker.Pending);
        Assert.False(broker.Resolve(request.Id, approved: true));
    }

    [Fact]
    public async Task Approval_with_grant_for_creates_a_grant_that_covers_similar_requests()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var client = GatewayFixture.NewClient();
        var request = NewRequest(Now.AddMinutes(2), client);
        var grantsChanged = 0;
        broker.GrantsChanged += (_, _) => grantsChanged++;

        var pending = broker.RequestAsync(request, default);
        Assert.True(broker.Resolve(request.Id, approved: true, grantFor: TimeSpan.FromMinutes(10)));

        Assert.Equal(ApprovalDecision.Approved, await pending);
        var grant = Assert.Single(broker.Grants);
        Assert.Equal(client.ClientId, grant.ClientId);
        Assert.Equal("VENDAS_DEV", grant.ConnectionName);
        Assert.Equal([StatementKind.Update], grant.Operations);
        Assert.Equal(["CLIENTES"], grant.Objects);
        Assert.Equal(Now.AddMinutes(10), grant.ExpiresAt);
        Assert.Equal(1, grantsChanged);

        Assert.Same(grant, broker.FindGrant(NewRequest(Now.AddMinutes(2), client)));
        Assert.Null(broker.FindGrant(NewRequest(Now.AddMinutes(2), GatewayFixture.NewClient("Cursor"))));
        Assert.Null(broker.FindGrant(NewRequest(Now.AddMinutes(2), client, StatementKind.Delete)));
        Assert.Null(broker.FindGrant(NewRequest(Now.AddMinutes(2), client, objects: "PEDIDOS")));
    }

    [Fact]
    public async Task Approval_without_grant_for_creates_no_grant()
    {
        var broker = new ApprovalBroker(new FakeTimeProvider(Now));
        var request = NewRequest(Now.AddMinutes(2));

        var pending = broker.RequestAsync(request, default);
        broker.Resolve(request.Id, approved: true);
        await pending;

        Assert.Empty(broker.Grants);
        Assert.Null(broker.FindGrant(request));
    }

    [Fact]
    public async Task Denial_or_zero_duration_with_grant_for_creates_no_grant()
    {
        var broker = new ApprovalBroker(new FakeTimeProvider(Now));
        var denied = NewRequest(Now.AddMinutes(2));
        var zero = NewRequest(Now.AddMinutes(2));

        var first = broker.RequestAsync(denied, default);
        Assert.True(broker.Resolve(denied.Id, approved: false, grantFor: TimeSpan.FromMinutes(10)));
        var second = broker.RequestAsync(zero, default);
        Assert.True(broker.Resolve(zero.Id, approved: true, grantFor: TimeSpan.Zero));

        Assert.Equal(ApprovalDecision.Denied, await first);
        Assert.Equal(ApprovalDecision.Approved, await second);
        Assert.Empty(broker.Grants);
    }

    [Fact]
    public async Task A_request_no_longer_pending_never_leaves_a_grant()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var request = NewRequest(Now.AddSeconds(30));

        var pending = broker.RequestAsync(request, default);
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(ApprovalDecision.Expired, await pending);

        Assert.False(broker.Resolve(request.Id, approved: true, grantFor: TimeSpan.FromMinutes(10)));
        Assert.Empty(broker.Grants);
    }

    [Fact]
    public async Task Request_that_cannot_be_granted_is_approved_without_a_grant()
    {
        var broker = new ApprovalBroker(new FakeTimeProvider(Now));
        var anonymous = NewRequest(Now.AddMinutes(2), new ClientContext { Name = "Anonymous" });
        var ddl = NewRequest(Now.AddMinutes(2), kind: StatementKind.Ddl);

        var first = broker.RequestAsync(anonymous, default);
        var second = broker.RequestAsync(ddl, default);
        Assert.True(broker.Resolve(anonymous.Id, approved: true, grantFor: TimeSpan.FromMinutes(10)));
        Assert.True(broker.Resolve(ddl.Id, approved: true, grantFor: TimeSpan.FromMinutes(10)));

        Assert.Equal(ApprovalDecision.Approved, await first);
        Assert.Equal(ApprovalDecision.Approved, await second);
        Assert.Empty(broker.Grants);
        Assert.Null(broker.FindGrant(anonymous));
    }

    [Fact]
    public async Task Grant_expires_with_the_fake_clock()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(broker, NewRequest(Now.AddMinutes(2), client), TimeSpan.FromMinutes(10));
        var grantsChanged = 0;
        broker.GrantsChanged += (_, _) => grantsChanged++;

        time.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        Assert.NotNull(broker.FindGrant(NewRequest(Now.AddMinutes(12), client)));
        Assert.Equal(0, grantsChanged);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(broker.FindGrant(NewRequest(Now.AddMinutes(12), client)));
        Assert.Empty(broker.Grants);
        Assert.Equal(1, grantsChanged);
    }

    [Fact]
    public async Task Revoke_ends_one_grant()
    {
        var broker = new ApprovalBroker(new FakeTimeProvider(Now));
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(broker, NewRequest(Now.AddMinutes(2), client), TimeSpan.FromMinutes(10));
        await ApproveWithGrant(broker, NewRequest(Now.AddMinutes(2), client, objects: "PEDIDOS"), TimeSpan.FromMinutes(10));
        var grantsChanged = 0;
        broker.GrantsChanged += (_, _) => grantsChanged++;
        var clientes = broker.FindGrant(NewRequest(Now.AddMinutes(2), client))!;

        Assert.True(broker.Revoke(clientes.Id));
        Assert.False(broker.Revoke(clientes.Id));
        Assert.False(broker.Revoke(Guid.NewGuid()));

        Assert.Null(broker.FindGrant(NewRequest(Now.AddMinutes(2), client)));
        Assert.NotNull(broker.FindGrant(NewRequest(Now.AddMinutes(2), client, objects: "PEDIDOS")));
        Assert.Equal(1, grantsChanged);
    }

    [Fact]
    public async Task Revoke_all_ends_every_grant()
    {
        var broker = new ApprovalBroker(new FakeTimeProvider(Now));
        await ApproveWithGrant(broker, NewRequest(Now.AddMinutes(2)), TimeSpan.FromMinutes(10));
        await ApproveWithGrant(broker, NewRequest(Now.AddMinutes(2), objects: "PEDIDOS"), TimeSpan.FromMinutes(10));
        var grantsChanged = 0;
        broker.GrantsChanged += (_, _) => grantsChanged++;

        broker.RevokeAll();
        broker.RevokeAll();

        Assert.Empty(broker.Grants);
        Assert.Equal(1, grantsChanged);
    }

    [Fact]
    public async Task Grants_are_soonest_to_expire_first_and_a_same_scope_grant_replaces_the_old_one()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var client = GatewayFixture.NewClient();
        await ApproveWithGrant(broker, NewRequest(Now.AddMinutes(2), client), TimeSpan.FromMinutes(10));
        await ApproveWithGrant(broker, NewRequest(Now.AddMinutes(2), client, objects: "PEDIDOS"), TimeSpan.FromMinutes(5));

        Assert.Equal(["PEDIDOS", "CLIENTES"], broker.Grants.Select(grant => grant.Objects[0]));

        time.Advance(TimeSpan.FromMinutes(1));
        await ApproveWithGrant(broker, NewRequest(Now.AddMinutes(3), client), TimeSpan.FromMinutes(10));

        Assert.Equal(2, broker.Grants.Count);
        Assert.Equal(Now.AddMinutes(11), broker.FindGrant(NewRequest(Now.AddMinutes(3), client))!.ExpiresAt);
    }

    private static async Task ApproveWithGrant(ApprovalBroker broker, ApprovalRequest request, TimeSpan grantFor)
    {
        var pending = broker.RequestAsync(request, default);
        Assert.True(broker.Resolve(request.Id, approved: true, grantFor));
        Assert.Equal(ApprovalDecision.Approved, await pending);
    }

    /// <summary>A single-statement request on VENDAS_DEV (an UPDATE of CLIENTES unless told otherwise).</summary>
    private static ApprovalRequest NewRequest(
        DateTimeOffset expiresAt,
        ClientContext? client = null,
        StatementKind kind = StatementKind.Update,
        string objects = "CLIENTES")
    {
        var statement = Analyses.Statement(kind, objects: objects);
        return new()
        {
            RequestedAt = Now,
            ExpiresAt = expiresAt,
            Client = client ?? GatewayFixture.NewClient(),
            ConnectionName = "VENDAS_DEV",
            Sql = "UPDATE T SET A = 1",
            Operations = [kind],
            Permissions = Analyses.Of(statement).RequiredPermissions.ToArray(),
            Statements = [statement],
        };
    }
}

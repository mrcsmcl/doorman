namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;
using Microsoft.Extensions.Time.Testing;

/// <summary>Events, ordering and decisions of <see cref="ApprovalBroker"/>.</summary>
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
    public async Task Grant_members_are_inert_until_grants_are_implemented()
    {
        var time = new FakeTimeProvider(Now);
        var broker = new ApprovalBroker(time);
        var request = NewRequest(Now.AddMinutes(2));
        var grantsChanged = 0;
        broker.GrantsChanged += (_, _) => grantsChanged++;

        var pending = broker.RequestAsync(request, default);
        Assert.True(broker.Resolve(request.Id, approved: true, grantFor: TimeSpan.FromMinutes(10)));

        Assert.Equal(ApprovalDecision.Approved, await pending);
        Assert.Empty(broker.Grants);
        Assert.Null(broker.FindGrant(request));
        Assert.False(broker.Revoke(Guid.NewGuid()));
        broker.RevokeAll();
        Assert.Equal(0, grantsChanged);
    }

    private static ApprovalRequest NewRequest(DateTimeOffset expiresAt) =>
        new()
        {
            RequestedAt = Now,
            ExpiresAt = expiresAt,
            Client = GatewayFixture.NewClient(),
            ConnectionName = "VENDAS_DEV",
            Sql = "UPDATE T SET A = 1",
        };
}

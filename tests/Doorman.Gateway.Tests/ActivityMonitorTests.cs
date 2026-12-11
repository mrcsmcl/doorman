namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway;
using Microsoft.Extensions.Time.Testing;

/// <summary>Sessions, running queries and cancellation of <see cref="ActivityMonitor"/>.</summary>
public sealed class ActivityMonitorTests
{
    [Fact]
    public void Recording_activity_upserts_the_session_and_raises_changed_each_time()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var monitor = new ActivityMonitor(time);
        var changes = 0;
        monitor.Changed += (_, _) => changes++;
        var client = GatewayFixture.NewClient("Claude Code");

        monitor.RecordClientActivity(client);
        time.Advance(TimeSpan.FromSeconds(10));
        monitor.RecordClientActivity(client);

        var session = Assert.Single(monitor.Sessions);
        Assert.Equal(2, session.RequestCount);
        Assert.Equal(GatewayFixture.Start, session.FirstSeenAt);
        Assert.Equal(GatewayFixture.Start.AddSeconds(10), session.LastSeenAt);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Sessions_are_limited_to_the_last_fifteen_minutes_and_most_recent_first()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var monitor = new ActivityMonitor(time);
        var old = GatewayFixture.NewClient("Old");
        var recent = GatewayFixture.NewClient("Recent");
        monitor.RecordClientActivity(old);

        time.Advance(TimeSpan.FromMinutes(10));
        monitor.RecordClientActivity(recent);

        time.Advance(TimeSpan.FromMinutes(6));
        var sessions = monitor.Sessions;

        var session = Assert.Single(sessions);
        Assert.Equal("Recent", session.Client.Name);

        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(monitor.Sessions);
    }

    [Fact]
    public void Sessions_are_ordered_most_recent_first()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var monitor = new ActivityMonitor(time);
        monitor.RecordClientActivity(GatewayFixture.NewClient("First"));
        time.Advance(TimeSpan.FromMinutes(1));
        monitor.RecordClientActivity(GatewayFixture.NewClient("Second"));

        Assert.Equal(new[] { "Second", "First" }, monitor.Sessions.Select(session => session.Client.Name));
    }

    [Fact]
    public void Begin_query_lists_it_until_the_registration_is_disposed()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var monitor = new ActivityMonitor(time);
        var changes = 0;
        monitor.Changed += (_, _) => changes++;
        var query = NewQuery(time);
        using var cts = new CancellationTokenSource();

        var registration = monitor.BeginQuery(query, cts);
        Assert.Equal(query.Id, Assert.Single(monitor.Running).Id);

        registration.Dispose();
        registration.Dispose();

        Assert.Empty(monitor.Running);
        Assert.Equal(2, changes);
        Assert.False(monitor.Cancel(query.Id));
    }

    [Fact]
    public void Cancel_cancels_the_token_once_and_returns_true_only_the_first_time()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var monitor = new ActivityMonitor(time);
        var query = NewQuery(time);
        using var cts = new CancellationTokenSource();
        using var registration = monitor.BeginQuery(query, cts);

        Assert.True(monitor.Cancel(query.Id));
        Assert.True(cts.IsCancellationRequested);
        Assert.False(monitor.Cancel(query.Id));
        Assert.False(monitor.Cancel(Guid.NewGuid()));
        Assert.Empty(monitor.Running);
    }

    [Fact]
    public void Running_queries_start_in_the_running_state()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var monitor = new ActivityMonitor(time);
        using var cts = new CancellationTokenSource();
        using var registration = monitor.BeginQuery(NewQuery(time), cts);

        Assert.Equal(RunningQueryState.Running, Assert.Single(monitor.Running).State);
    }

    [Fact]
    public void Set_state_changes_the_state_of_a_running_query_and_raises_changed()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var monitor = new ActivityMonitor(time);
        var query = NewQuery(time);
        using var cts = new CancellationTokenSource();
        using var registration = monitor.BeginQuery(query, cts);
        var changes = 0;
        monitor.Changed += (_, _) => changes++;

        monitor.SetState(query.Id, RunningQueryState.AwaitingApproval);

        var running = Assert.Single(monitor.Running);
        Assert.Equal(RunningQueryState.AwaitingApproval, running.State);
        Assert.Equal(query.SqlPreview, running.SqlPreview);
        Assert.Equal(1, changes);

        monitor.SetState(query.Id, RunningQueryState.AwaitingApproval);
        Assert.Equal(1, changes);

        monitor.SetState(query.Id, RunningQueryState.Running);
        Assert.Equal(RunningQueryState.Running, Assert.Single(monitor.Running).State);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Set_state_does_nothing_for_an_unknown_or_finished_query()
    {
        var time = new FakeTimeProvider(GatewayFixture.Start);
        var monitor = new ActivityMonitor(time);
        var query = NewQuery(time);
        using var cts = new CancellationTokenSource();
        var registration = monitor.BeginQuery(query, cts);
        registration.Dispose();
        var changes = 0;
        monitor.Changed += (_, _) => changes++;

        monitor.SetState(query.Id, RunningQueryState.AwaitingApproval);
        monitor.SetState(Guid.NewGuid(), RunningQueryState.AwaitingApproval);

        Assert.Empty(monitor.Running);
        Assert.Equal(0, changes);
    }

    private static RunningQuery NewQuery(TimeProvider time) =>
        new()
        {
            StartedAt = time.GetUtcNow(),
            Client = GatewayFixture.NewClient(),
            ConnectionName = "VENDAS_DEV",
            Tool = "run_query",
            SqlPreview = "SELECT 1 FROM DUAL",
        };
}

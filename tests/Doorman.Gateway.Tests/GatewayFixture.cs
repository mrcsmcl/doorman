namespace Doorman.Gateway.Tests;

using Doorman.Core;
using Doorman.Gateway.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

/// <summary>Wires a real <see cref="QueryGateway"/> with fakes for storage, vault, analyzer and provider.</summary>
internal sealed class GatewayFixture
{
    public static readonly DateTimeOffset Start = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    public GatewayFixture()
    {
        Time = new FakeTimeProvider(Start);
        Approvals = new ApprovalBroker(Time);
        Activity = new ActivityMonitor(Time);
        Gateway = new QueryGateway(
            Vault,
            Control,
            Connections,
            Analyzer,
            new FakeProviderFactory(Provider),
            Approvals,
            Activity,
            History,
            SavedQueries,
            Settings,
            Time,
            NullLogger<QueryGateway>.Instance);
    }

    public FakeTimeProvider Time { get; }

    public FakeVault Vault { get; } = new();

    public GatewayControl Control { get; } = new();

    public FakeConnectionRepository Connections { get; } = new();

    public FakeAnalyzer Analyzer { get; } = new();

    public FakeProvider Provider { get; } = new();

    public ApprovalBroker Approvals { get; }

    public ActivityMonitor Activity { get; }

    public FakeHistory History { get; } = new();

    public FakeSavedQueries SavedQueries { get; } = new();

    public FakeSettings Settings { get; } = new();

    public QueryGateway Gateway { get; }

    /// <summary>A registered, unrestricted client.</summary>
    public static ClientContext NewClient(string name = "Claude Code", params Guid[] allowedConnectionIds) =>
        new()
        {
            ClientId = Guid.NewGuid(),
            Name = name,
            AllowedConnectionIds = allowedConnectionIds,
        };

    /// <summary>Permission set with the given rules; anything not listed is denied.</summary>
    public static PermissionSet Permissions(params (SqlPermission Permission, bool RequiresApproval)[] rules)
    {
        var set = PermissionSet.ReadOnly;
        foreach (var (permission, requiresApproval) in rules)
        {
            set = set.With(permission, new PermissionRule(true, requiresApproval));
        }

        return set;
    }

    /// <summary>An enabled Oracle connection in Development unless told otherwise.</summary>
    public static ConnectionProfile NewProfile(
        string name = "VENDAS_DEV",
        PermissionSet? permissions = null,
        ConnectionRules? rules = null,
        bool enabled = true,
        DateTimeOffset? enabledUntil = null,
        byte[]? encryptedPassword = null,
        EnvironmentKind environment = EnvironmentKind.Development,
        bool useWallet = false) =>
        new()
        {
            UseWallet = useWallet,
            Name = name,
            Kind = DatabaseKind.Oracle,
            Environment = environment,
            DataSource = "db.test:1521/TEST",
            Username = "user",
            EncryptedPassword = encryptedPassword,
            IsEnabled = enabled,
            EnabledUntil = enabledUntil,
            Permissions = permissions ?? PermissionSet.ReadOnly,
            Rules = rules ?? new ConnectionRules(),
        };

    /// <summary>Stores a profile in the fake repository and returns it.</summary>
    public ConnectionProfile AddConnection(ConnectionProfile profile)
    {
        Connections.Add(profile);
        return profile;
    }

    /// <summary>Connection with read-only permissions, for tests that only need a valid target.</summary>
    public ConnectionProfile AddReadOnlyConnection(string name = "VENDAS_DEV", ConnectionRules? rules = null) =>
        AddConnection(NewProfile(name: name, rules: rules));

    /// <summary>Waits until the broker raises Requested and returns the request.</summary>
    public static Task<ApprovalRequest> WaitForRequest(ApprovalBroker broker)
    {
        var completion = new TaskCompletionSource<ApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.Requested += (_, request) => completion.TrySetResult(request);
        return completion.Task;
    }

    /// <summary>Waits until a query is registered with the activity monitor (its statement deadline is armed by then).</summary>
    public Task<RunningQuery> WaitForRunning()
    {
        var completion = new TaskCompletionSource<RunningQuery>(TaskCreationOptions.RunContinuationsAsynchronously);
        Activity.Changed += (_, _) =>
        {
            var running = Activity.Running;
            if (running.Count == 1)
            {
                completion.TrySetResult(running[0]);
            }
        };

        var already = Activity.Running;
        if (already.Count == 1)
        {
            completion.TrySetResult(already[0]);
        }

        return completion.Task;
    }
}

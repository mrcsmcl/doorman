using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace Doorman.Bridge.Tests;

public sealed class BridgeEndToEndTests
{
    private const string TokenVariable = "DOORMAN_TEST_TOKEN";
    private const string RefusedMessage =
        "Doorman refused the token. Ask the user to create a client in Doorman > Clientes de IA " +
        "and set the token in " + TokenVariable + ".";

    [Fact]
    public async Task ToolsList_ReturnsRemoteToolWithDescriptionAndAnnotation()
    {
        using var timeout = Timeout();
        await using var server = await EchoServer.StartAsync(cancellationToken: timeout.Token);
        await using var bridge = await BridgeHarness.StartAsync(OptionsFor(server), EchoServer.ValidToken, timeout.Token);

        var tools = (await bridge.Client.ListToolsAsync(new ListToolsRequestParams(), timeout.Token)).Tools;

        var echo = Assert.Single(tools, tool => tool.Name == "echo");
        Assert.Equal("Returns the text it receives.", echo.Description);
        Assert.True(echo.Annotations?.ReadOnlyHint);
    }

    [Fact]
    public async Task ToolsCall_ReturnsRemoteResult()
    {
        using var timeout = Timeout();
        await using var server = await EchoServer.StartAsync(cancellationToken: timeout.Token);
        await using var bridge = await BridgeHarness.StartAsync(OptionsFor(server), EchoServer.ValidToken, timeout.Token);

        var result = await Echo(bridge, "hello from the AI", timeout.Token);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal("hello from the AI", TextOf(result));
    }

    [Fact]
    public async Task WrongToken_ListsNoToolsAndCallsReportRefusedToken()
    {
        using var timeout = Timeout();
        await using var server = await EchoServer.StartAsync(cancellationToken: timeout.Token);
        await using var bridge = await BridgeHarness.StartAsync(OptionsFor(server), "wrong-token", timeout.Token);

        var tools = (await bridge.Client.ListToolsAsync(new ListToolsRequestParams(), timeout.Token)).Tools;
        Assert.Empty(tools);

        AssertFailure(await Echo(bridge, "x", timeout.Token), "TokenRejected", RefusedMessage);
    }

    [Fact]
    public async Task NoToken_IsRefusedLikeAWrongToken()
    {
        using var timeout = Timeout();
        await using var server = await EchoServer.StartAsync(cancellationToken: timeout.Token);
        await using var bridge = await BridgeHarness.StartAsync(OptionsFor(server), null, timeout.Token);

        AssertFailure(await Echo(bridge, "x", timeout.Token), "TokenRejected", RefusedMessage);
    }

    [Fact]
    public async Task DoormanStopped_ListsNoToolsAndCallsReportUnavailable_AndReconnectsWhenBack()
    {
        using var timeout = Timeout();
        var server = await EchoServer.StartAsync(cancellationToken: timeout.Token);
        var options = OptionsFor(server);
        await using var bridge = await BridgeHarness.StartAsync(options, EchoServer.ValidToken, timeout.Token);

        Assert.Single((await bridge.Client.ListToolsAsync(new ListToolsRequestParams(), timeout.Token)).Tools);

        await server.DisposeAsync();

        Assert.Empty((await bridge.Client.ListToolsAsync(new ListToolsRequestParams(), timeout.Token)).Tools);
        AssertFailure(
            await Echo(bridge, "x", timeout.Token),
            "BridgeUnavailable",
            $"Doorman is not running or cannot be reached at {options.Url}. Ask the user to open Doorman.");

        // Doorman comes back on the same port: the next request connects again.
        await using var restarted = await EchoServer.StartAsync(server.Port, timeout.Token);

        var recovered = await Echo(bridge, "back", timeout.Token);
        Assert.NotEqual(true, recovered.IsError);
        Assert.Equal("back", TextOf(recovered));
    }

    private static CancellationTokenSource Timeout() => new(TimeSpan.FromSeconds(60));

    private static BridgeOptions OptionsFor(EchoServer server) => new(server.Endpoint, TokenVariable, Verbose: false);

    private static async Task<CallToolResult> Echo(BridgeHarness bridge, string text, CancellationToken cancellationToken) =>
        await bridge.Client.CallToolAsync(
            "echo",
            new Dictionary<string, object?> { ["text"] = text },
            cancellationToken: cancellationToken);

    private static string TextOf(CallToolResult result) =>
        Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static void AssertFailure(CallToolResult result, string reason, string message)
    {
        Assert.True(result.IsError);
        using var document = JsonDocument.Parse(TextOf(result));
        var root = document.RootElement;
        Assert.Equal("Failed", root.GetProperty("outcome").GetString());
        Assert.Equal(reason, root.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("detail").ValueKind);
        Assert.Equal(message, root.GetProperty("message").GetString());
    }
}

using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Doorman.Assistant.Tests;

/// <summary>Answers instead of the network and keeps what was sent. No test ever opens a socket.</summary>
internal sealed class FakeHttp : HttpMessageHandler
{
    public sealed record Sent(Uri Uri, Dictionary<string, string> Headers, string Body)
    {
        public JsonObject Json => JsonNode.Parse(Body)!.AsObject();
    }

    public List<Sent> Requests { get; } = [];

    public Func<CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        _ => Task.FromResult(AnthropicAnswer("ok"));

    public HttpClient Client() => new(this) { Timeout = Timeout.InfiniteTimeSpan };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(new Sent(
            request.RequestUri!,
            request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
            await request.Content!.ReadAsStringAsync(cancellationToken)));
        return await Respond(cancellationToken);
    }

    public void Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        Respond = _ => Task.FromResult(Response(new MemoryStream(Encoding.UTF8.GetBytes(body)), status));

    public static HttpResponseMessage Response(Stream body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StreamContent(body) };

    public static string Events(params string[] data) => string.Concat(data.Select(d => $"data: {d}\n\n"));

    public static string Anthropic(string text, string stopReason = "end_turn", int input = 1000, int output = 200) => Events(
        $$$"""{"type":"message_start","message":{"usage":{"input_tokens":{{{input}}},"output_tokens":1} } }""",
        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"abc"}}""",
        """{"type":"ping"}""",
        """{"type":"something_new"}""",
        $$$"""{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":{{{JsonValue.Create(text)!.ToJsonString()}}} }}""",
        """{"type":"content_block_stop","index":1}""",
        $$$"""{"type":"message_delta","delta":{"stop_reason":"{{{stopReason}}}"},"usage":{"output_tokens":{{{output}}} }}""",
        """{"type":"message_stop"}""");

    public static HttpResponseMessage AnthropicAnswer(string text) =>
        Response(new MemoryStream(Encoding.UTF8.GetBytes(Anthropic(text))));
}

/// <summary>Gives one byte per read, then ends, waits for the cancellation, or fails.</summary>
internal sealed class SlowStream(string text, SlowStream.End end = SlowStream.End.Close) : Stream
{
    public enum End
    {
        Close,
        Hang,
        Fail,
    }

    private readonly byte[] _bytes = Encoding.UTF8.GetBytes(text);
    private int _position;

    public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_position < _bytes.Length)
        {
            buffer.Span[0] = _bytes[_position++];
            return 1;
        }

        Drained.TrySetResult();
        if (end == End.Hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return end == End.Fail ? throw new IOException("connection reset") : 0;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

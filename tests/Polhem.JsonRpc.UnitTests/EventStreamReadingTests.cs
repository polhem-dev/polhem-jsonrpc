using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Polhem.JsonRpc.Client;

namespace Polhem.JsonRpc.UnitTests;

/// <summary>
/// How <see cref="HttpTransport"/> and <see cref="JsonRpcConnector"/> read an event stream, against bytes written by
/// hand: line endings, comments and fields the SSE specification allows, limits, and messages that do not belong.
/// </summary>
public sealed class EventStreamReadingTests
{
    private const string Item0 = """{"jsonrpc":"2.0","method":"rpc.item","params":{"id":1,"value":{"index":0}}}""";
    private const string Item1 = """{"jsonrpc":"2.0","method":"rpc.item","params":{"id":1,"value":{"index":1}}}""";
    private const string Final = """{"jsonrpc":"2.0","id":1,"result":{"written":2}}""";

    private static JsonRpcRequest Request() => new("Stream.Count", null, JsonRpcId.FromNumber(1));

    // Serves the bytes as an event stream, a few bytes per read, so that lines and line endings fall across reads.
    private sealed class EventStreamHandler(Func<Stream> body, string mediaType = "text/event-stream",
        HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string? Accept { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Accept = request.Headers.Accept.ToString();
            var content = new StreamContent(body());
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }

    // Sends its first bytes, then nothing more until the read is cancelled.
    private sealed class StallingStream(byte[] first) : Stream
    {
        private bool _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                first.CopyTo(buffer);
                return first.Length;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TrickleStream(byte[] bytes, int bytesPerRead) : Stream
    {
        private int _position;

        public long Delivered => _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(Math.Min(count, bytesPerRead), bytes.Length - _position);
            Array.Copy(bytes, _position, buffer, offset, read);
            _position += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Never ends and never sends a line break.
    private sealed class EndlessLineStream : Stream
    {
        public long Delivered { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Delivered == 0)
            {
                "data: "u8.CopyTo(buffer.AsSpan(offset));
                Delivered = 6;
                return 6;
            }
            buffer.AsSpan(offset, count).Fill((byte)'x');
            Delivered += count;
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpTransport Transport(string body, int bytesPerRead = 3) =>
        Transport(() => new TrickleStream(Encoding.UTF8.GetBytes(body), bytesPerRead));

    private static HttpTransport Transport(Func<Stream> body, string mediaType = "text/event-stream",
        HttpStatusCode status = HttpStatusCode.OK) =>
        new(new HttpClient(new EventStreamHandler(body, mediaType, status)) { BaseAddress = new Uri("http://localhost/") });

    private static HttpTransport JsonTransport(Func<Stream> body) => Transport(body, "application/json");

    private static async Task<(List<JsonRpcRequest> Notifications, JsonRpcResponse Response)> ReadAsync(HttpTransport transport)
    {
        var notifications = new List<JsonRpcRequest>();
        var response = await transport.SendStreamingAsync(Request(), (notification, _) =>
        {
            notifications.Add(notification);
            return ValueTask.CompletedTask;
        });
        return (notifications, response);
    }

    [Theory(DisplayName = "Event stream: events separated by LF, CRLF or CR are read alike, whatever the reads split")]
    [InlineData("\n", 1)]
    [InlineData("\r\n", 1)]
    [InlineData("\r", 1)]
    [InlineData("\r\n", 7)]
    [InlineData("\n", 4096)]
    public async Task SendStreamingAsync_LineEndings_AreReadAlike(string newline, int bytesPerRead)
    {
        var body = $"data: {Item0}{newline}{newline}data: {Item1}{newline}{newline}data: {Final}{newline}{newline}";

        var (notifications, response) = await ReadAsync(Transport(body, bytesPerRead));

        Assert.Equal(2, notifications.Count);
        Assert.Equal(1, notifications[1].Params!.Value.GetProperty("value").GetProperty("index").GetInt32());
        Assert.Equal(2, response.Result!.Value.GetProperty("written").GetInt32());
    }

    [Fact(DisplayName = "Event stream: comments, the event, id and retry fields, unknown fields and events without data are skipped")]
    public async Task SendStreamingAsync_OtherLines_AreSkipped()
    {
        var body = $": ping\n\nevent: message\nid: 4\nretry: 100\nfoo: bar\ndata: {Item0}\n\n: ping\n\nid: 5\n\nevent: x\n\ndata: {Final}\n\n";

        var (notifications, response) = await ReadAsync(Transport(body));

        Assert.Single(notifications);
        Assert.Equal(JsonRpcId.FromNumber(1), response.Id);
    }

    [Fact(DisplayName = "Event stream: several data lines of one event are joined with a line feed, and a value without the space after the colon is read")]
    public async Task SendStreamingAsync_MultilineData_IsJoined()
    {
        var body = "data: {\"jsonrpc\":\"2.0\",\ndata:\"id\":1,\ndata: \"result\":\ndata:\ndata: {\"written\":2}}\n\n";

        var (_, response) = await ReadAsync(Transport(body));

        Assert.Equal(2, response.Result!.Value.GetProperty("written").GetInt32());
    }

    [Theory(DisplayName = "Event stream: a byte order mark at the start of the stream is skipped, whatever the reads split")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(64)]
    public async Task SendStreamingAsync_ByteOrderMark_IsSkipped(int bytesPerRead)
    {
        byte[] body = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes($"data: {Item0}\n\ndata: {Final}\n\n")];

        var (notifications, response) = await ReadAsync(Transport(() => new TrickleStream(body, bytesPerRead)));

        Assert.Single(notifications);
        Assert.Equal(JsonRpcId.FromNumber(1), response.Id);
    }

    [Fact(DisplayName = "Event stream: the first bytes of a byte order mark followed by other bytes are kept as part of the first line")]
    public async Task SendStreamingAsync_PartialByteOrderMark_IsKept()
    {
        byte[] body = [0xEF, 0xBB, .. Encoding.UTF8.GetBytes($"data: {Final}\n\n")];

        // Kept, the two bytes start the name of the line, which is then no data line, and no final response comes.
        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(Transport(() => new TrickleStream(body, 1))));
    }

    [Fact(DisplayName = "Event stream: a byte order mark after the start of the stream is not skipped")]
    public async Task SendStreamingAsync_LaterByteOrderMark_IsKept()
    {
        var first = Encoding.UTF8.GetBytes($"data: {Item0}\n\n");
        byte[] body = [.. first, 0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes($"data: {Final}\n\n")];

        // The second read starts with the mark, so a reader that skipped one at the start of any read would find the
        // final response. Kept, the mark starts the name of the line, which is then no data line, and no final response comes.
        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(Transport(() => new TrickleStream(body, first.Length))));
    }

    [Fact(DisplayName = "Event stream: the final response ends the call, whatever the stream sends after it")]
    public async Task SendStreamingAsync_AfterFinalResponse_StopsReading()
    {
        var (notifications, response) = await ReadAsync(Transport($"data: {Final}\n\ndata: {Item0}\n\ndata: not json\n\n"));

        Assert.Empty(notifications);
        Assert.Equal(2, response.Result!.Value.GetProperty("written").GetInt32());
    }

    [Theory(DisplayName = "Event stream: a stream that ends before its final response is refused, an unfinished last event included")]
    [InlineData("")]
    [InlineData("data: " + Item0 + "\n\n")]
    [InlineData("data: " + Final + "\n")]
    public async Task SendStreamingAsync_EndsBeforeFinal_ThrowsJsonException(string body)
    {
        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(Transport(body)));
    }

    [Fact(DisplayName = "Event stream: a request with an id is refused, because a server may not call the client")]
    public async Task SendStreamingAsync_RequestFromServer_ThrowsJsonException()
    {
        var body = """data: {"jsonrpc":"2.0","method":"client.ask","id":9}""" + "\n\n" + $"data: {Final}\n\n";

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(Transport(body)));
    }

    [Fact(DisplayName = "Event stream: an event that is not JSON is refused")]
    public async Task SendStreamingAsync_EventNotJson_ThrowsJsonException()
    {
        await Assert.ThrowsAnyAsync<JsonException>(() => ReadAsync(Transport("data: {oops\n\n")));
    }

    [Fact(DisplayName = "Event stream: a line longer than MaxStreamEventSize is refused before its end arrives")]
    public async Task SendStreamingAsync_EndlessLine_StopsAtLimit()
    {
        var stream = new EndlessLineStream();
        var transport = Transport(() => stream);
        transport.MaxStreamEventSize = 64 * 1024;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(transport));

        Assert.Contains("MaxStreamEventSize", error.Message, StringComparison.Ordinal);
        Assert.True(stream.Delivered <= (64 + 16) * 1024 + 6, $"Read {stream.Delivered} bytes.");
    }

    [Fact(DisplayName = "Event stream: data lines that together pass MaxStreamEventSize are refused")]
    public async Task SendStreamingAsync_DataLinesPassLimit_ThrowsInvalidData()
    {
        var line = "data: " + new string('x', 600) + "\n";
        var transport = Transport(line + line + "\n" + $"data: {Final}\n\n");
        transport.MaxStreamEventSize = 1000;

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(transport));
    }

    [Fact(DisplayName = "Event stream: an event exactly MaxStreamEventSize long is read")]
    public async Task SendStreamingAsync_EventAtLimit_IsRead()
    {
        var transport = Transport($"data: {Final}\n\n");
        transport.MaxStreamEventSize = Final.Length;

        var (_, response) = await ReadAsync(transport);

        Assert.Equal(JsonRpcId.FromNumber(1), response.Id);
    }

    [Fact(DisplayName = "Event stream: comments count toward MaxStreamSize")]
    public async Task SendStreamingAsync_CommentsPassStreamLimit_ThrowsInvalidData()
    {
        var transport = Transport(string.Concat(Enumerable.Repeat(": ping\n\n", 100)) + $"data: {Final}\n\n");
        transport.MaxStreamSize = 400;

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(transport));
    }

    [Fact(DisplayName = "Event stream: a stream exactly MaxStreamSize long is read")]
    public async Task SendStreamingAsync_StreamAtLimit_IsRead()
    {
        var body = $"data: {Final}\n\n";
        var transport = Transport(body);
        transport.MaxStreamSize = Encoding.UTF8.GetByteCount(body);

        var (_, response) = await ReadAsync(transport);

        Assert.Equal(JsonRpcId.FromNumber(1), response.Id);
    }

    [Fact(DisplayName = "Event stream: an event stream with a status that is not a success is refused")]
    public async Task SendStreamingAsync_EventStreamWithErrorStatus_ThrowsHttpRequestException()
    {
        var transport = Transport(() => new MemoryStream(Encoding.UTF8.GetBytes($"data: {Final}\n\n")),
            status: HttpStatusCode.InternalServerError);

        await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(transport));
    }

    [Fact(DisplayName = "Event stream: a JSON answer to a streamed call is read as the final response")]
    public async Task SendStreamingAsync_JsonAnswer_IsTheResponse()
    {
        var (notifications, response) = await ReadAsync(JsonTransport(() => new TrickleStream(Encoding.UTF8.GetBytes(Final), 7)));

        Assert.Empty(notifications);
        Assert.Equal(2, response.Result!.Value.GetProperty("written").GetInt32());
    }

    [Fact(DisplayName = "Event stream: a JSON answer exactly MaxStreamEventSize long is read")]
    public async Task SendStreamingAsync_JsonAnswerAtLimit_IsRead()
    {
        var transport = JsonTransport(() => new MemoryStream(Encoding.UTF8.GetBytes(Final)));
        transport.MaxStreamEventSize = Final.Length;

        var (_, response) = await ReadAsync(transport);

        Assert.Equal(JsonRpcId.FromNumber(1), response.Id);
    }

    [Fact(DisplayName = "Event stream: a JSON answer longer than MaxStreamEventSize is refused before its end arrives")]
    public async Task SendStreamingAsync_EndlessJsonAnswer_StopsAtLimit()
    {
        var stream = new EndlessLineStream();
        var transport = JsonTransport(() => stream);
        transport.MaxStreamEventSize = 64 * 1024;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(transport)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains("MaxStreamEventSize", error.Message, StringComparison.Ordinal);
        Assert.True(stream.Delivered <= (64 + 16) * 1024 + 6, $"Read {stream.Delivered} bytes.");
    }

    [Fact(DisplayName = "Event stream: a JSON answer longer than a MaxStreamSize below MaxStreamEventSize is refused")]
    public async Task SendStreamingAsync_JsonAnswerPassesStreamLimit_ThrowsInvalidData()
    {
        var transport = JsonTransport(() => new MemoryStream(Encoding.UTF8.GetBytes(Final)));
        transport.MaxStreamSize = Final.Length - 1;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(transport));

        Assert.Contains("MaxStreamSize", error.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Event stream: a caller that cancels while a JSON answer is silent gets a cancellation, not a timeout")]
    public async Task SendStreamingAsync_CallerCancelsStalledJsonAnswer_ThrowsCanceled()
    {
        var transport = JsonTransport(() => new StallingStream(Encoding.UTF8.GetBytes(Final[..10])));
        transport.StreamIdleTimeout = TimeSpan.FromSeconds(30);
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            transport.SendStreamingAsync(Request(), (_, _) => ValueTask.CompletedTask, caller.Token)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Fact(DisplayName = "Event stream: a JSON answer silent for longer than StreamIdleTimeout fails with TimeoutException")]
    public async Task SendStreamingAsync_StalledJsonAnswer_ThrowsTimeout()
    {
        var transport = JsonTransport(() => new StallingStream(Encoding.UTF8.GetBytes(Final[..10])));
        transport.StreamIdleTimeout = TimeSpan.FromMilliseconds(200);

        await Assert.ThrowsAsync<TimeoutException>(() => ReadAsync(transport)).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact(DisplayName = "Event stream: a streamed call asks for both JSON and an event stream")]
    public async Task SendStreamingAsync_Request_AcceptsJsonAndEventStream()
    {
        var handler = new EventStreamHandler(() => new MemoryStream(Encoding.UTF8.GetBytes($"data: {Final}\n\n")));
        var transport = new HttpTransport(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        await transport.SendStreamingAsync(Request(), (_, _) => ValueTask.CompletedTask);

        Assert.Equal("application/json, text/event-stream", handler.Accept);
    }

    [Fact(DisplayName = "Event stream: a notification cannot be sent as a streamed call")]
    public async Task SendStreamingAsync_Notification_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Transport($"data: {Final}\n\n")
            .SendStreamingAsync(new JsonRpcRequest("Stream.Count", null), (_, _) => ValueTask.CompletedTask));
    }

    // NOTE: the READMEs in both languages ("Limits on the client"), the XML docs of the properties and ADR-005,
    // decision 8, state these values. Change them there too.
    [Fact(DisplayName = "Event stream: by default an event may hold 4 MiB, a stream 64 MiB, and a stream may go 60 seconds without data")]
    public void Limits_NewTransport_AreTheDocumentedDefaults()
    {
        using var http = new HttpClient();
        var transport = new HttpTransport(http);

        Assert.Equal(4 * 1024 * 1024, transport.MaxStreamEventSize);
        Assert.Equal(64L * 1024 * 1024, transport.MaxStreamSize);
        Assert.Equal(TimeSpan.FromSeconds(60), transport.StreamIdleTimeout);
    }

    [Theory(DisplayName = "Event stream: a limit of zero or less is refused")]
    [InlineData(0)]
    [InlineData(-1)]
    public void Limits_ZeroOrLess_AreRefused(int value)
    {
        var transport = Transport("");

        Assert.Throws<ArgumentOutOfRangeException>(() => transport.MaxStreamEventSize = value);
        Assert.Throws<ArgumentOutOfRangeException>(() => transport.MaxStreamSize = value);
        Assert.Throws<ArgumentOutOfRangeException>(() => transport.StreamIdleTimeout = TimeSpan.FromSeconds(value));
    }

    [Fact(DisplayName = "Client: a notification other than rpc.item is skipped")]
    public async Task InvokeStreamingAsync_OtherNotification_IsSkipped()
    {
        var other = """{"jsonrpc":"2.0","method":"rpc.progress","params":{"id":1}}""";
        var connector = new JsonRpcConnector(Transport($"data: {other}\n\ndata: {Item0}\n\ndata: {Final}\n\n"));
        var items = new List<int>();

        await connector.InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", null, (item, _) => { items.Add(item.Index); return ValueTask.CompletedTask; });

        Assert.Equal([0], items);
    }

    [Fact(DisplayName = "Client: the token an item reaches its callback with is cancelled with the caller's token")]
    public async Task InvokeStreamingAsync_ItemToken_FollowsCallerToken()
    {
        var connector = new JsonRpcConnector(Transport($"data: {Item0}\n\ndata: {Final}\n\n"));
        using var caller = new CancellationTokenSource();
        var cancelledInCallback = false;

        // The callback cancels the caller's token and reads its own, so the token it was handed must follow the caller's.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            connector.InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", null, async (_, token) =>
            {
                await caller.CancelAsync();
                cancelledInCallback = token.IsCancellationRequested;
            }, caller.Token));

        Assert.True(cancelledInCallback);
    }

    [Theory(DisplayName = "Client: an item that names another request, or has no id or value, is refused")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":2,"value":{"index":0}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":"1","value":{"index":0}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"value":{"index":0}}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":{"id":1}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"rpc.item","params":[1,{"index":0}]}""")]
    public async Task InvokeStreamingAsync_ForeignItem_ThrowsJsonException(string item)
    {
        var connector = new JsonRpcConnector(Transport($"data: {item}\n\ndata: {Final}\n\n"));

        await Assert.ThrowsAsync<JsonException>(() =>
            connector.InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", null, (_, _) => ValueTask.CompletedTask));
    }

    [Fact(DisplayName = "Client: an item of a call with a string id is matched by that string")]
    public async Task InvokeStreamingAsync_StringId_MatchesItems()
    {
        var item = """{"jsonrpc":"2.0","method":"rpc.item","params":{"id":"call-1","value":{"index":3}}}""";
        var final = """{"jsonrpc":"2.0","id":"call-1","result":{"written":1}}""";
        var connector = new JsonRpcConnector(Transport($"data: {item}\n\ndata: {final}\n\n"),
            new JsonRpcClientOptions { IdGenerator = () => JsonRpcId.FromString("call-1") });
        var items = new List<int>();

        var result = await connector.InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", null, (i, _) => { items.Add(i.Index); return ValueTask.CompletedTask; });

        Assert.Equal([3], items);
        Assert.Equal(1, result!.Written);
    }

    [Fact(DisplayName = "Client: a final response with the id of another request is refused")]
    public async Task InvokeStreamingAsync_FinalForOtherRequest_ThrowsJsonException()
    {
        var connector = new JsonRpcConnector(Transport("""data: {"jsonrpc":"2.0","id":5,"result":{"written":0}}""" + "\n\n"));

        await Assert.ThrowsAsync<JsonException>(() =>
            connector.InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", null, (_, _) => ValueTask.CompletedTask));
    }

    [Fact(DisplayName = "Client: items can be read as JsonElement without serializer metadata")]
    public async Task InvokeStreamingAsync_JsonElementItems_AreHandedOver()
    {
        var connector = new JsonRpcConnector(Transport($"data: {Item0}\n\ndata: {Final}\n\n"));
        var items = new List<JsonElement>();

        await connector.InvokeStreamingAsync<JsonElement, JsonElement>("Stream.Count", null, (item, _) => { items.Add(item); return ValueTask.CompletedTask; });

        Assert.Equal(0, Assert.Single(items).GetProperty("index").GetInt32());
    }

    [Fact(DisplayName = "Client: interceptors see the request and the final response of a streamed call")]
    public async Task InvokeStreamingAsync_Interceptors_SeeRequestAndResponse()
    {
        var interceptor = new RecordingInterceptor();
        var options = new JsonRpcClientOptions();
        options.Interceptors.Add(interceptor);
        var connector = new JsonRpcConnector(Transport($"data: {Item0}\n\ndata: {Final}\n\n"), options);

        await connector.InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", null, (_, _) => ValueTask.CompletedTask);

        Assert.Equal(["request Stream.Count", "response 1"], interceptor.Seen);
    }

    [Fact(DisplayName = "Client: a streamed call over a transport that cannot stream throws NotSupportedException")]
    public async Task InvokeStreamingAsync_PlainTransport_ThrowsNotSupported()
    {
        var connector = new JsonRpcConnector(new PlainTransport());

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            connector.InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", null, (_, _) => ValueTask.CompletedTask));
    }

    private sealed class RecordingInterceptor : IJsonRpcClientInterceptor
    {
        public List<string> Seen { get; } = [];

        public ValueTask OnRequestAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            Seen.Add($"request {request.Method}");
            return ValueTask.CompletedTask;
        }

        public ValueTask OnResponseAsync(JsonRpcRequest request, JsonRpcResponse response, CancellationToken cancellationToken)
        {
            Seen.Add($"response {response.Id}");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PlainTransport : IJsonRpcTransport
    {
        public Task<JsonRpcResponse?> SendAsync(JsonRpcRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not expected to be called.");

        public Task<IReadOnlyList<JsonRpcResponse>> SendBatchAsync(IReadOnlyList<JsonRpcRequest> requests, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not expected to be called.");
    }
}

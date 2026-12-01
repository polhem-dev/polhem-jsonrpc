using System.Net;
using System.Text;
using System.Text.Json;
using Polhem.JsonRpc.Client;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.UnitTests;

public sealed class HttpStreamingTests
{
    private const string EventStream = "text/event-stream";
    private const string Both = "application/json, text/event-stream";

    private static readonly Uri s_endpoint = new("/api", UriKind.Relative);

    private static string Call(string method, string parameters, int id = 7) =>
        $$"""{"jsonrpc":"2.0","method":"{{method}}","params":{{parameters}},"id":{{id}}}""";

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string body, string? accept)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, s_endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (accept is not null) { message.Headers.TryAddWithoutValidation("Accept", accept); }
        return await client.SendAsync(message);
    }

    // The data of each event, read as the SSE specification says for the events this server writes.
    private static List<JsonElement> Events(string body) =>
    [
        .. body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(block => block.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal)).ToList())
            .Where(lines => lines.Count > 0)
            .Select(lines => JsonDocument.Parse(string.Join('\n', lines.Select(line => line["data: ".Length..]))).RootElement.Clone()),
    ];

    private static JsonRpcConnector Connector(HttpClient client, Action<HttpTransport>? configure = null, JsonRpcClientOptions? options = null)
    {
        var transport = new HttpTransport(client, s_endpoint);
        configure?.Invoke(transport);
        return new JsonRpcConnector(transport, options);
    }

    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) { return false; }
            await Task.Delay(20);
        }
        return true;
    }

    [Fact(DisplayName = "HTTP: a streaming method is answered with an event stream of its items, then its response, and headers that keep proxies from buffering it")]
    public async Task Post_StreamingMethod_WritesEventStream()
    {
        await using var host = await StreamingHost.StartAsync();

        using var response = await PostAsync(host.Client, Call("Stream.Count", """{"count":3,"tag":"http-raw"}"""), Both);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(EventStream, response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoCache);
        Assert.Equal("no", Assert.Single(response.Headers.GetValues("X-Accel-Buffering")));
        var events = Events(await response.Content.ReadAsStringAsync());
        Assert.Equal(4, events.Count);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("rpc.item", events[i].GetProperty("method").GetString());
            Assert.False(events[i].TryGetProperty("id", out _));
            Assert.Equal(7, events[i].GetProperty("params").GetProperty("id").GetInt32());
            Assert.Equal(i, events[i].GetProperty("params").GetProperty("value").GetProperty("index").GetInt32());
        }
        Assert.Equal(7, events[3].GetProperty("id").GetInt32());
        Assert.Equal(3, events[3].GetProperty("result").GetProperty("written").GetInt32());
    }

    [Theory(DisplayName = "HTTP: a streaming method is not run for a client that does not name text/event-stream, and is answered with -32600 streaming-required")]
    [InlineData(null)]
    [InlineData("application/json")]
    [InlineData("*/*")]
    [InlineData("text/*")]
    [InlineData("application/json, text/event-stream;q=0")]
    public async Task Post_StreamingMethodWithoutEventStream_IsRefused(string? accept)
    {
        await using var host = await StreamingHost.StartAsync();
        var tag = $"http-refused-{accept}";

        using var response = await PostAsync(host.Client, Call("Stream.Count", $$"""{"count":1,"tag":"{{tag}}"}"""), accept);

        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = body.RootElement.GetProperty("error");
        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, error.GetProperty("code").GetInt32());
        Assert.Equal("streaming-required", error.GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain(tag, StreamTarget.Ran);
    }

    [Fact(DisplayName = "HTTP: a method that does not stream is answered with JSON and the chosen status, even when the client accepts a stream")]
    public async Task Post_OrdinaryMethodAcceptingStream_IsAnsweredWithJson()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StatusCodeSelector = r => r.Error is null ? 201 : 500);

        using var response = await PostAsync(host.Client, Call("Stream.Subtract", """{"minuend":5,"subtrahend":2}"""), Both);

        Assert.Equal((HttpStatusCode)201, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(3, body.RootElement.GetProperty("result").GetProperty("difference").GetInt32());
    }

    [Fact(DisplayName = "HTTP: a call refused before its method runs is answered with JSON and the chosen status, even when the client accepts a stream")]
    public async Task Post_UnknownMethodAcceptingStream_IsAnsweredWithJson()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StatusCodeSelector = r => r.Error is null ? 200 : 404);

        using var response = await PostAsync(host.Client, Call("Stream.Missing", "{}"), Both);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
    }

    [Fact(DisplayName = "HTTP: a streaming method called as a notification is not run and is answered with 204, even when the client accepts a stream")]
    public async Task Post_StreamingNotification_Returns204()
    {
        await using var host = await StreamingHost.StartAsync();

        using var response = await PostAsync(host.Client, """{"jsonrpc":"2.0","method":"Stream.Count","params":{"count":1,"tag":"http-notification"}}""", Both);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.DoesNotContain("http-notification", StreamTarget.Ran);
    }

    [Fact(DisplayName = "HTTP: a batch is answered with a JSON array even when the client accepts a stream, and its streaming call is refused")]
    public async Task Post_BatchAcceptingStream_IsAnsweredWithJsonArray()
    {
        await using var host = await StreamingHost.StartAsync();
        var batch = $"[{Call("Stream.Count", """{"count":1,"tag":"http-batch"}""", 1)},{Call("Stream.Subtract", """{"minuend":5,"subtrahend":2}""", 2)}]";

        using var response = await PostAsync(host.Client, batch, Both);

        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Array, body.RootElement.ValueKind);
        var refused = body.RootElement.EnumerateArray().Single(r => r.GetProperty("id").GetInt32() == 1);
        Assert.Equal("streaming-not-allowed-in-batch", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain("http-batch", StreamTarget.Ran);
    }

    [Fact(DisplayName = "HTTP: a request with a byte order mark still takes the streaming path")]
    public async Task Post_StreamingRequestWithByteOrderMark_WritesEventStream()
    {
        await using var host = await StreamingHost.StartAsync();

        using var response = await PostAsync(host.Client, "﻿" + Call("Stream.Count", """{"count":1,"tag":"http-bom"}"""), Both);

        Assert.Equal(EventStream, response.Content.Headers.ContentType!.MediaType);
    }

    [Fact(DisplayName = "HTTP: a streaming method that fails after an item ends the stream with an error response, under status 200 whatever the selector says")]
    public async Task Post_StreamingMethodFails_EndsWithErrorEvent()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StatusCodeSelector = _ => 500);

        using var response = await PostAsync(host.Client, Call("Stream.FailAfter", """{"text":"one"}"""), Both);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = Events(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, events.Count);
        Assert.Equal("one", events[0].GetProperty("params").GetProperty("value").GetProperty("text").GetString());
        Assert.Equal(-32050, events[1].GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact(DisplayName = "HTTP: an SSE comment is written while a method writes nothing for the keep-alive interval")]
    public async Task Post_IdleStream_WritesKeepAliveComment()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StreamKeepAliveInterval = TimeSpan.FromMilliseconds(50));

        using var response = await PostAsync(host.Client, Call("Stream.Slow", """{"count":2,"delayMilliseconds":300}"""), Both);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(": ping\n\n", body, StringComparison.Ordinal);
        var events = Events(body);
        Assert.Equal(3, events.Count);
        Assert.Equal(2, events[^1].GetProperty("result").GetProperty("written").GetInt32());
        // Nothing follows the final response, not even a comment.
        Assert.EndsWith("\"id\":7}\n\n", body, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "HTTP: no SSE comment is written when the keep-alive is turned off")]
    public async Task Post_KeepAliveOff_WritesNoComment()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StreamKeepAliveInterval = null);

        using var response = await PostAsync(host.Client, Call("Stream.Slow", """{"count":2,"delayMilliseconds":150}"""), Both);

        Assert.DoesNotContain(": ping", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Client over HTTP: a streamed call hands each item to the callback in order, then returns the result")]
    public async Task InvokeStreamingAsync_OverHttp_ReturnsItemsThenResult()
    {
        await using var host = await StreamingHost.StartAsync();
        var items = new List<int>();

        var result = await Connector(host.Client).InvokeStreamingAsync<CountItem, CountResponse>(
            "Stream.Count", new CountRequest(5, "http-client"), (item, _) => { items.Add(item.Index); return ValueTask.CompletedTask; });

        Assert.Equal([0, 1, 2, 3, 4], items);
        Assert.Equal(5, result!.Written);
    }

    [Fact(DisplayName = "Client over HTTP: a streamed call and the same call in process give the same items and the same result")]
    public async Task InvokeStreamingAsync_HttpAndInProcess_Agree()
    {
        await using var host = await StreamingHost.StartAsync();
        var local = new JsonRpcConnector(new InProcessTransport(new JsonRpcDispatcher(new JsonRpcServerOptions { ObjectFactory = new TestObjectFactory() })));
        var overHttp = new List<int>();
        var inProcess = new List<int>();

        var remote = await Connector(host.Client).InvokeStreamingAsync<CountItem, CountResponse>(
            "Stream.Count", new CountRequest(3, "http-parity-remote"), (item, _) => { overHttp.Add(item.Index); return ValueTask.CompletedTask; });
        var direct = await local.InvokeStreamingAsync<CountItem, CountResponse>(
            "Stream.Count", new CountRequest(3, "http-parity-local"), (item, _) => { inProcess.Add(item.Index); return ValueTask.CompletedTask; });

        Assert.Equal(inProcess, overHttp);
        Assert.Equal(direct, remote);
    }

    [Fact(DisplayName = "Client over HTTP: an error after items is thrown once the items have reached the callback")]
    public async Task InvokeStreamingAsync_ErrorAfterItem_ThrowsAfterItem()
    {
        await using var host = await StreamingHost.StartAsync();
        var items = new List<string>();

        var error = await Assert.ThrowsAsync<JsonRpcErrorException>(() => Connector(host.Client).InvokeStreamingAsync<FailAfterItem, FailAfterResponse>(
            "Stream.FailAfter", new FailAfterRequest("first"), (item, _) => { items.Add(item.Text); return ValueTask.CompletedTask; }));

        Assert.Equal(-32050, error.Code);
        Assert.Equal(["first"], items);
    }

    [Fact(DisplayName = "Client over HTTP: a method that does not stream is called through the streaming API with no items")]
    public async Task InvokeStreamingAsync_OrdinaryMethod_ReturnsResultWithoutItems()
    {
        await using var host = await StreamingHost.StartAsync();
        var called = false;

        var result = await Connector(host.Client).InvokeStreamingAsync<CountItem, SubtractResponse>(
            "Stream.Subtract", new SubtractRequest(9, 4), (_, _) => { called = true; return ValueTask.CompletedTask; });

        Assert.Equal(5, result!.Difference);
        Assert.False(called);
    }

    [Fact(DisplayName = "Client over HTTP: keep-alive comments are skipped and do not reach the callback")]
    public async Task InvokeStreamingAsync_KeepAliveComments_AreSkipped()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StreamKeepAliveInterval = TimeSpan.FromMilliseconds(30));
        var items = new List<int>();

        var result = await Connector(host.Client).InvokeStreamingAsync<SlowItem, SlowResponse>(
            "Stream.Slow", new SlowRequest(3, 120), (item, _) => { items.Add(item.Index); return ValueTask.CompletedTask; });

        Assert.Equal([0, 1, 2], items);
        Assert.Equal(3, result!.Written);
    }

    [Fact(DisplayName = "Client over TestServer: each item reaches the callback while the method is still running, not with the response")]
    public async Task InvokeStreamingAsync_TestServer_DeliversEachItemAsWritten()
    {
        await using var host = await StreamingHost.StartAsync();
        await AssertDeliveredAsWrittenAsync(host, "handshake-testserver");
    }

    [Fact(DisplayName = "Client over Kestrel: each item reaches the callback while the method is still running, not with the response")]
    public async Task InvokeStreamingAsync_Kestrel_DeliversEachItemAsWritten()
    {
        await using var host = await StreamingHost.StartKestrelAsync();
        await AssertDeliveredAsWrittenAsync(host, "handshake-kestrel");
    }

    [Fact(DisplayName = "Client over HTTP: each item is flushed through a middleware that buffers the response body")]
    public async Task InvokeStreamingAsync_BufferingMiddleware_DeliversEachItemAsWritten()
    {
        await using var host = await StreamingHost.StartBufferedAsync();
        await AssertDeliveredAsWrittenAsync(host, "handshake-buffered");
    }

    // The method writes one item and waits for the callback to have it before it writes another and returns, so the
    // call completes only if the first item arrived on its own.
    private static async Task AssertDeliveredAsWrittenAsync(StreamingHost host, string tag)
    {
        var received = StreamTarget.Received.GetOrAdd(tag, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var items = new List<int>();

        await Connector(host.Client).InvokeStreamingAsync<HandshakeItem, HandshakeResponse>(
            "Stream.Handshake", new HandshakeRequest(tag),
            (item, _) =>
            {
                items.Add(item.Index);
                if (item.Index == 0) { received.TrySetResult(); }
                return ValueTask.CompletedTask;
            });

        Assert.Equal([0, 1], items);
    }

    [Fact(DisplayName = "Client over Kestrel: HttpClient.Timeout stops applying once the headers of a stream have arrived")]
    public async Task InvokeStreamingAsync_LongerThanHttpClientTimeout_Completes()
    {
        await using var host = await StreamingHost.StartKestrelAsync(http => http.StreamKeepAliveInterval = TimeSpan.FromMilliseconds(100));
        host.Client.Timeout = TimeSpan.FromMilliseconds(400);
        var items = new List<int>();

        var result = await Connector(host.Client).InvokeStreamingAsync<SlowItem, SlowResponse>(
            "Stream.Slow", new SlowRequest(4, 300), (item, _) => { items.Add(item.Index); return ValueTask.CompletedTask; });

        Assert.Equal(4, result!.Written);
        Assert.Equal([0, 1, 2, 3], items);
    }

    [Fact(DisplayName = "Client over Kestrel: JsonRpcClientOptions.Timeout still covers the whole streamed call")]
    public async Task InvokeStreamingAsync_LongerThanClientTimeout_IsCancelled()
    {
        await using var host = await StreamingHost.StartKestrelAsync(http => http.StreamKeepAliveInterval = TimeSpan.FromMilliseconds(50));
        var connector = Connector(host.Client, options: new JsonRpcClientOptions { Timeout = TimeSpan.FromMilliseconds(300) });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connector.InvokeStreamingAsync<SlowItem, SlowResponse>(
            "Stream.Slow", new SlowRequest(10, 200), (_, _) => ValueTask.CompletedTask));
    }

    [Fact(DisplayName = "Client over HTTP: a stream silent for longer than StreamIdleTimeout fails with TimeoutException and cancels the method")]
    public async Task InvokeStreamingAsync_SilentStream_ThrowsTimeoutAndCancelsServer()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StreamKeepAliveInterval = null);
        const string Tag = "http-idle";

        await Assert.ThrowsAsync<TimeoutException>(() => Connector(host.Client, t => t.StreamIdleTimeout = TimeSpan.FromMilliseconds(200))
            .InvokeStreamingAsync<WaitItem, WaitResponse>("Stream.Wait", new WaitRequest(Tag), (_, _) => ValueTask.CompletedTask));

        Assert.True(await EventuallyAsync(() => StreamTarget.SawCancellation.ContainsKey(Tag)));
        Assert.True(StreamTarget.SawCancellation[Tag]);
    }

    [Fact(DisplayName = "Client over HTTP: keep-alive comments count as data, so a quiet method outlasts StreamIdleTimeout")]
    public async Task InvokeStreamingAsync_KeepAliveWithinIdleTimeout_Completes()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StreamKeepAliveInterval = TimeSpan.FromMilliseconds(50));

        var result = await Connector(host.Client, t => t.StreamIdleTimeout = TimeSpan.FromMilliseconds(250))
            .InvokeStreamingAsync<SlowItem, SlowResponse>("Stream.Slow", new SlowRequest(2, 600), (_, _) => ValueTask.CompletedTask);

        Assert.Equal(2, result!.Written);
    }

    [Fact(DisplayName = "Client over HTTP: the time the callback takes does not count against StreamIdleTimeout")]
    public async Task InvokeStreamingAsync_SlowCallback_IsNotIdleTime()
    {
        await using var host = await StreamingHost.StartAsync(http => http.StreamKeepAliveInterval = null);

        var result = await Connector(host.Client, t => t.StreamIdleTimeout = TimeSpan.FromMilliseconds(200))
            .InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", new CountRequest(2, "http-slow-callback"),
                async (_, cancellationToken) => await Task.Delay(500, cancellationToken));

        Assert.Equal(2, result!.Written);
    }

    [Fact(DisplayName = "Client over HTTP: an item larger than MaxStreamEventSize fails with InvalidDataException that names the limit")]
    public async Task InvokeStreamingAsync_EventTooLarge_ThrowsInvalidData()
    {
        await using var host = await StreamingHost.StartAsync();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Connector(host.Client, t => t.MaxStreamEventSize = 1000)
            .InvokeStreamingAsync<BigItem, BigResponse>("Stream.Big", new BigRequest(2000), (_, _) => ValueTask.CompletedTask));

        Assert.Contains("MaxStreamEventSize", error.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Client over HTTP: a stream longer than MaxStreamSize fails with InvalidDataException that names the limit")]
    public async Task InvokeStreamingAsync_StreamTooLarge_ThrowsInvalidData()
    {
        await using var host = await StreamingHost.StartAsync();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Connector(host.Client, t => t.MaxStreamSize = 500)
            .InvokeStreamingAsync<CountItem, CountResponse>("Stream.Count", new CountRequest(50, "http-too-long"), (_, _) => ValueTask.CompletedTask));

        Assert.Contains("MaxStreamSize", error.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Client over HTTP: an exception from the callback propagates and cancels the method on the server")]
    public async Task InvokeStreamingAsync_CallbackThrows_PropagatesAndCancelsServer()
    {
        await using var host = await StreamingHost.StartAsync();
        const string Tag = "http-callback-throws";

        // Bounded, so that a call whose item never reaches the callback fails the test instead of hanging the run.
        await Assert.ThrowsAsync<FormatException>(() => Connector(host.Client).InvokeStreamingAsync<WaitItem, WaitResponse>(
            "Stream.Wait", new WaitRequest(Tag), (_, _) => throw new FormatException("rejected by the caller")))
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(await EventuallyAsync(() => StreamTarget.SawCancellation.ContainsKey(Tag)));
    }

    [Fact(DisplayName = "Client over Kestrel: cancelling a streamed call cancels the method on the server")]
    public async Task InvokeStreamingAsync_CallerCancels_CancelsServer()
    {
        await using var host = await StreamingHost.StartKestrelAsync();
        const string Tag = "http-caller-cancels";
        using var cancellation = new CancellationTokenSource();
        var reached = false;

        // Bounded, so that a call whose item never reaches the callback fails the test instead of hanging the run.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Connector(host.Client).InvokeStreamingAsync<WaitItem, WaitResponse>(
            "Stream.Wait", new WaitRequest(Tag), async (_, _) =>
            {
                reached = true;
                await cancellation.CancelAsync();
            }, cancellation.Token))
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(reached);
        Assert.True(await EventuallyAsync(() => StreamTarget.SawCancellation.ContainsKey(Tag)));
    }

    [Fact(DisplayName = "Client over Kestrel: the headers of a stream arrive when the method starts, before its first item")]
    public async Task Post_StreamingMethod_SendsHeadersBeforeFirstItem()
    {
        await using var host = await StreamingHost.StartKestrelAsync();
        const string Tag = "http-late-headers";
        var received = StreamTarget.Received.GetOrAdd(Tag, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        using var message = new HttpRequestMessage(HttpMethod.Post, s_endpoint)
        {
            Content = new StringContent(Call("Stream.Late", $$"""{"tag":"{{Tag}}"}"""), Encoding.UTF8, "application/json"),
        };
        message.Headers.TryAddWithoutValidation("Accept", Both);

        // The method writes nothing until the headers are here, so they can only arrive before its first item.
        using var response = await host.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(5));
        received.SetResult();

        Assert.Equal(EventStream, response.Content.Headers.ContentType!.MediaType);
        var events = Events(await response.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, events.Count);
    }
}

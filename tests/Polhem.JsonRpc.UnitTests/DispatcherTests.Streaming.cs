using System.Text.Json;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.UnitTests;

public partial class DispatcherTests
{
    private static JsonRpcRequest StreamRequest(string method, string paramsJson, JsonRpcId? id = null) =>
        new(method, DispatcherFixture.Element(paramsJson), id ?? JsonRpcId.FromNumber(7));

    private static string NewTag() => Guid.NewGuid().ToString("N");

    private static string? Reason(JsonRpcResponse response) =>
        response.Error?.Data is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("reason", out var reason)
            ? reason.GetString()
            : null;

    [Fact(DisplayName = "A streaming method's items reach the caller in order as rpc.item notifications with the request id, then its response")]
    public async Task SendStreamingAsync_StreamingMethod_DeliversItemsThenResponse()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var received = new List<JsonRpcRequest>();

        var response = await transport.SendStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 3, "tag": "{{NewTag()}}"}""", JsonRpcId.FromString("call-1")),
            (notification, _) => { received.Add(notification); return ValueTask.CompletedTask; });

        Assert.Equal(3, response.Result!.Value.GetProperty("written").GetInt32());
        Assert.Equal(JsonRpcId.FromString("call-1"), response.Id);
        Assert.Equal(3, received.Count);
        for (var i = 0; i < received.Count; i++)
        {
            Assert.Equal("rpc.item", received[i].Method);
            Assert.True(received[i].IsNotification);
            Assert.Equal("call-1", received[i].Params!.Value.GetProperty("id").GetString());
            Assert.Equal(i, received[i].Params!.Value.GetProperty("value").GetProperty("index").GetInt32());
        }
    }

    [Fact(DisplayName = "A numeric request id is written as a number in the params of every item")]
    public async Task SendStreamingAsync_NumericId_WritesNumberInItems()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var ids = new List<JsonElement>();

        await transport.SendStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 1, "tag": "{{NewTag()}}"}""", JsonRpcId.FromNumber(42)),
            (notification, _) => { ids.Add(notification.Params!.Value.GetProperty("id").Clone()); return ValueTask.CompletedTask; });

        Assert.Equal(42, Assert.Single(ids).GetInt64());
    }

    [Fact(DisplayName = "A write completes only when the caller has taken the item, so a slow reader holds the method back")]
    public async Task SendStreamingAsync_SlowReader_HoldsMethodBack()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = 0;

        var call = transport.SendStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 2, "tag": "{{NewTag()}}"}"""),
            async (_, _) =>
            {
                if (Interlocked.Increment(ref received) == 1)
                {
                    firstArrived.SetResult();
                    await release.Task;
                }
            });
        await firstArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);

        Assert.False(call.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref received));
        release.SetResult();
        var response = await call.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, response.Result!.Value.GetProperty("written").GetInt32());
        Assert.Equal(2, received);
    }

    [Fact(DisplayName = "Writes from several threads are sent one at a time, and every item arrives")]
    public async Task SendStreamingAsync_ConcurrentWrites_SerializesAndDeliversAll()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var inside = 0;
        var overlapped = false;
        var received = new List<(int Writer, int Index)>();

        var response = await transport.SendStreamingAsync(
            StreamRequest("Stream.Parallel", """{"writers": 4, "itemsEach": 25}"""),
            async (notification, _) =>
            {
                if (Interlocked.Increment(ref inside) != 1) { overlapped = true; }
                await Task.Yield();
                var value = notification.Params!.Value.GetProperty("value");
                received.Add((value.GetProperty("writer").GetInt32(), value.GetProperty("index").GetInt32()));
                Interlocked.Decrement(ref inside);
            });

        Assert.True(response.IsSuccess);
        Assert.False(overlapped);
        Assert.Equal(100, received.Count);
        foreach (var writer in received.GroupBy(item => item.Writer))
        {
            Assert.Equal(Enumerable.Range(0, 25), writer.Select(item => item.Index));
        }
    }

    [Fact(DisplayName = "A streaming method that throws keeps the items it wrote and is answered with its error")]
    public async Task SendStreamingAsync_MethodThrowsAfterItem_KeepsItemAndReturnsError()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var received = new List<JsonRpcRequest>();

        var response = await transport.SendStreamingAsync(
            StreamRequest("Stream.FailAfter", """{"text": "first"}"""),
            (notification, _) => { received.Add(notification); return ValueTask.CompletedTask; });

        Assert.Equal(-32050, response.Error!.Code);
        Assert.Equal("first", Assert.Single(received).Params!.Value.GetProperty("value").GetProperty("text").GetString());
    }

    [Fact(DisplayName = "Writing after the streaming method has returned throws InvalidOperationException")]
    public async Task WriteAsync_AfterMethodReturned_ThrowsInvalidOperation()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var tag = NewTag();
        await transport.SendStreamingAsync(StreamRequest("Stream.Keep", $$"""{"tag": "{{tag}}"}"""), (_, _) => ValueTask.CompletedTask);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await StreamTarget.Kept[tag].WriteAsync(new KeepItem(0)));
    }

    [Fact(DisplayName = "A writer still running when the method returns gets InvalidOperationException, not ObjectDisposedException")]
    public async Task WriteAsync_RacingMethodReturn_ThrowsInvalidOperation()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());

        // The end of the call meets the writer at a different point of a write each time; enough runs reach the ones
        // between taking the writer and letting it go.
        for (var run = 0; run < 50; run++)
        {
            var tag = NewTag();
            await transport.SendStreamingAsync(StreamRequest("Stream.Racing", $$"""{"tag": "{{tag}}"}"""), (_, _) => ValueTask.CompletedTask);

            await Assert.ThrowsAsync<InvalidOperationException>(() => StreamTarget.Writers[tag]).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact(DisplayName = "The token of a streaming call can still be read after the method has returned")]
    public async Task CancellationToken_AfterMethodReturned_CanBeRead()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var tag = NewTag();
        await transport.SendStreamingAsync(StreamRequest("Stream.Keep", $$"""{"tag": "{{tag}}"}"""), (_, _) => ValueTask.CompletedTask);

        var error = Record.Exception(() => StreamTarget.Kept[tag].CancellationToken.IsCancellationRequested);

        Assert.Null(error);
    }

    [Fact(DisplayName = "The token of a streaming call is no longer cancelled once the call has ended, even when the caller cancels afterwards")]
    public async Task CancellationToken_CallerCancelsAfterCallEnded_StaysUncancelled()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var tag = NewTag();
        using var caller = new CancellationTokenSource();
        await transport.SendStreamingAsync(StreamRequest("Stream.Keep", $$"""{"tag": "{{tag}}"}"""), (_, _) => ValueTask.CompletedTask, caller.Token);

        await caller.CancelAsync();

        Assert.False(StreamTarget.Kept[tag].CancellationToken.IsCancellationRequested);
    }

    [Fact(DisplayName = "The response waits for a write the method did not await, so it comes after that item")]
    public async Task DispatchStreamingAsync_UnawaitedWrite_ResponseWaitsForIt()
    {
        var tag = NewTag();
        var sink = new BlockingSink();
        StreamTarget.InSink[tag] = sink.Entered;

        var call = DispatcherFixture.Create().DispatchStreamingAsync(
            StreamRequest("Stream.Unawaited", $$"""{"tag": "{{tag}}"}"""), DispatcherFixture.Http(), sink);
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The method returns as soon as the write is in the sink; the call must still wait for the write.
        await Task.Delay(100);

        Assert.False(call.IsCompleted);
        sink.Release.SetResult();
        var response = await call.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(response!.IsSuccess);
        Assert.Equal(["rpc.item"], sink.Written);
    }

    [Fact(DisplayName = "Items are serialized inside the writer's turn, so an item serializer that numbers them numbers them in the order they are sent")]
    public async Task SendStreamingAsync_ConcurrentWrites_NumberedInSendOrder()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create(o => o.Filters.Add(new NumberingFilter())));
        var received = new List<int>();

        var response = await transport.SendStreamingAsync(
            StreamRequest("Stream.Parallel", """{"writers": 8, "itemsEach": 50}"""),
            async (notification, _) =>
            {
                await Task.Yield();
                received.Add(notification.Params!.Value.GetProperty("value").GetInt32());
            });

        Assert.True(response.IsSuccess);
        Assert.Equal(Enumerable.Range(0, 400), received);
    }

    [Fact(DisplayName = "A failed write that reaches the method only as the cancellation of its token still ends the call with the callback's exception")]
    public async Task SendStreamingAsync_CallbackThrowsWhileMethodWaitsOnToken_PropagatesCallbackException()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());

        var thrown = await Assert.ThrowsAsync<FormatException>(() => transport.SendStreamingAsync(
            StreamRequest("Stream.Detached", $$"""{"tag": "{{NewTag()}}"}"""),
            (_, _) => throw new FormatException("The reader cannot use the item."))).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("The reader cannot use the item.", thrown.Message);
    }

    [Theory(DisplayName = "The object of a streaming call is released whether the call succeeds, the callback throws or the caller cancels")]
    [InlineData("success")]
    [InlineData("callback-throws")]
    [InlineData("caller-cancels")]
    public async Task SendStreamingAsync_Object_IsReleased(string outcome)
    {
        var factory = new ReleaseRecordingFactory();
        var transport = new InProcessTransport(DispatcherFixture.Create(o => o.ObjectFactory = factory));
        using var cancellation = new CancellationTokenSource();
        var tag = NewTag();

        var call = outcome switch
        {
            "success" => transport.SendStreamingAsync(
                StreamRequest("Stream.Count", $$"""{"count": 2, "tag": "{{tag}}"}"""), (_, _) => ValueTask.CompletedTask),
            "callback-throws" => transport.SendStreamingAsync(
                StreamRequest("Stream.Count", $$"""{"count": 2, "tag": "{{tag}}"}"""), (_, _) => throw new FormatException("rejected")),
            _ => transport.SendStreamingAsync(
                StreamRequest("Stream.Wait", $$"""{"tag": "{{tag}}"}"""), async (_, _) => await cancellation.CancelAsync(), cancellation.Token),
        };
        await Record.ExceptionAsync(() => call.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(call.IsCompleted);
        Assert.Equal([typeof(StreamTarget)], factory.Released);
    }

    [Fact(DisplayName = "A streaming call refused because the caller cannot read a stream is refused before any filter runs")]
    public async Task DispatchAsync_StreamingMethodWithoutStream_RunsNoFilter()
    {
        var seen = new List<Type?>();
        var dispatcher = DispatcherFixture.Create(o => o.Filters.Add(new ItemTypeRecordingFilter(seen)));

        var response = await CallAsync(dispatcher, "Stream.Count", $$"""{"count": 1, "tag": "{{NewTag()}}"}""");

        Assert.Equal("streaming-required", Reason(response));
        Assert.Empty(seen);
    }

    [Fact(DisplayName = "A method that does not stream is answered as usual over the streaming API, with no items")]
    public async Task SendStreamingAsync_OrdinaryMethod_ReturnsResponseWithoutItems()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var received = 0;

        var response = await transport.SendStreamingAsync(
            StreamRequest("Stream.Subtract", """{"minuend": 5, "subtrahend": 3}"""),
            (_, _) => { received++; return ValueTask.CompletedTask; });

        Assert.Equal(2, response.Result!.Value.GetProperty("difference").GetInt32());
        Assert.Equal(0, received);
    }

    [Fact(DisplayName = "A notification cannot be sent as a streamed call, because it has no answer to stream")]
    public async Task SendStreamingAsync_Notification_ThrowsArgument()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var notification = new JsonRpcRequest("Stream.Count", DispatcherFixture.Element("""{"count": 1, "tag": "x"}"""));

        await Assert.ThrowsAsync<ArgumentException>(() => transport.SendStreamingAsync(notification, (_, _) => ValueTask.CompletedTask));
    }

    [Fact(DisplayName = "An exception from the caller's callback cancels the method and propagates instead of becoming an error response")]
    public async Task SendStreamingAsync_CallbackThrows_CancelsMethodAndPropagates()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var tag = NewTag();

        var thrown = await Assert.ThrowsAsync<FormatException>(() => transport.SendStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 5, "tag": "{{tag}}"}"""),
            (_, _) => throw new FormatException("The reader cannot use the item.")));

        Assert.Equal("The reader cannot use the item.", thrown.Message);
    }

    [Fact(DisplayName = "A method that catches the failed write still ends the call with the callback's exception, and sees its token cancelled")]
    public async Task SendStreamingAsync_MethodSwallowsFailedWrite_StillPropagates()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var tag = NewTag();

        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.SendStreamingAsync(
            StreamRequest("Stream.Swallow", $$"""{"tag": "{{tag}}"}"""),
            (_, _) => throw new InvalidOperationException("Reader gone")));

        Assert.True(StreamTarget.SawCancellation[tag]);
    }

    [Fact(DisplayName = "Cancelling the call cancels the token the streaming method holds")]
    public async Task SendStreamingAsync_CallerCancels_CancelsMethodToken()
    {
        var transport = new InProcessTransport(DispatcherFixture.Create());
        var tag = NewTag();
        using var cancellation = new CancellationTokenSource();

        var call = transport.SendStreamingAsync(
            StreamRequest("Stream.Wait", $$"""{"tag": "{{tag}}"}"""),
            async (_, _) => await cancellation.CancelAsync(),
            cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(StreamTarget.SawCancellation[tag]);
    }

    [Fact(DisplayName = "A streaming method called without a stream does not run and is answered with -32600, reason streaming-required")]
    public async Task DispatchAsync_StreamingMethod_ReturnsStreamingRequired()
    {
        var tag = NewTag();

        var response = await CallAsync(DispatcherFixture.Create(), "Stream.Count", $$"""{"count": 1, "tag": "{{tag}}"}""");

        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, response.Error!.Code);
        Assert.Equal("streaming-required", Reason(response));
        Assert.DoesNotContain(tag, StreamTarget.Ran);
    }

    [Fact(DisplayName = "A single streaming request in a message is answered with -32600, reason streaming-required, when the transport cannot stream")]
    public async Task DispatchMessageAsync_SingleStreamingRequest_ReturnsStreamingRequired()
    {
        var tag = NewTag();

        using var answer = await DispatcherFixture.RunAsync(DispatcherFixture.Create(),
            $$"""{"jsonrpc": "2.0", "method": "Stream.Count", "params": {"count": 1, "tag": "{{tag}}"}, "id": 1}""");

        var error = answer!.RootElement.GetProperty("error");
        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, error.GetProperty("code").GetInt32());
        Assert.Equal("streaming-required", error.GetProperty("data").GetProperty("reason").GetString());
        Assert.DoesNotContain(tag, StreamTarget.Ran);
    }

    [Fact(DisplayName = "In a batch only the streaming call is refused, with reason streaming-not-allowed-in-batch; the others run")]
    public async Task DispatchMessageAsync_BatchWithStreamingCall_RefusesOnlyThatCall()
    {
        var tag = NewTag();

        using var answer = await DispatcherFixture.RunAsync(DispatcherFixture.Create(), $$"""
            [
                {"jsonrpc": "2.0", "method": "Stream.Count", "params": {"count": 1, "tag": "{{tag}}"}, "id": 1},
                {"jsonrpc": "2.0", "method": "Spec.Subtract", "params": {"minuend": 5, "subtrahend": 3}, "id": 2}
            ]
            """);

        var responses = answer!.RootElement.EnumerateArray().ToDictionary(r => r.GetProperty("id").GetInt32());
        Assert.Equal(JsonRpcErrorCodes.InvalidRequest, responses[1].GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("streaming-not-allowed-in-batch", responses[1].GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(2, responses[2].GetProperty("result").GetProperty("difference").GetInt32());
        Assert.DoesNotContain(tag, StreamTarget.Ran);
    }

    [Fact(DisplayName = "A batch of request objects refuses its streaming call with reason streaming-not-allowed-in-batch")]
    public async Task DispatchBatchAsync_StreamingCall_ReturnsNotAllowedInBatch()
    {
        var tag = NewTag();

        var responses = await DispatcherFixture.Create().DispatchBatchAsync(
            [StreamRequest("Stream.Count", $$"""{"count": 1, "tag": "{{tag}}"}""")], DispatcherFixture.Http());

        Assert.Equal("streaming-not-allowed-in-batch", Reason(Assert.Single(responses)));
        Assert.DoesNotContain(tag, StreamTarget.Ran);
    }

    [Fact(DisplayName = "A streaming method called as a notification does not run and is not answered, with a stream or without")]
    public async Task DispatchStreamingAsync_Notification_DoesNotRun()
    {
        var dispatcher = DispatcherFixture.Create();
        var tag = NewTag();
        var notification = new JsonRpcRequest("Stream.Count", DispatcherFixture.Element($$"""{"count": 1, "tag": "{{tag}}"}"""));
        var sink = new RecordingSink();

        var streamed = await dispatcher.DispatchStreamingAsync(notification, DispatcherFixture.Http(), sink);
        var plain = await dispatcher.DispatchAsync(notification, DispatcherFixture.Http());

        Assert.Null(streamed);
        Assert.Null(plain);
        Assert.Empty(sink.Log);
        Assert.DoesNotContain(tag, StreamTarget.Ran);
    }

    [Fact(DisplayName = "The sink is started once, right before a streaming method runs and before its first item")]
    public async Task DispatchStreamingAsync_StreamingMethod_StartsSinkBeforeItems()
    {
        var sink = new RecordingSink();

        var response = await DispatcherFixture.Create().DispatchStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 2, "tag": "{{NewTag()}}"}"""), DispatcherFixture.Http(), sink);

        Assert.True(response!.IsSuccess);
        Assert.Equal(["start", "rpc.item", "rpc.item"], sink.Log);
    }

    [Fact(DisplayName = "The sink is not started for a method that does not stream, or for a streaming call a filter refuses")]
    public async Task DispatchStreamingAsync_OrdinaryMethodOrRefusedCall_DoesNotStartSink()
    {
        var ordinarySink = new RecordingSink();
        var refusedSink = new RecordingSink();

        var ordinary = await DispatcherFixture.Create().DispatchStreamingAsync(
            StreamRequest("Stream.Subtract", """{"minuend": 5, "subtrahend": 3}"""), DispatcherFixture.Http(), ordinarySink);
        var refused = await DispatcherFixture.Create(o => o.Filters.Add(new RejectingFilter())).DispatchStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 1, "tag": "{{NewTag()}}"}"""), DispatcherFixture.Http(), refusedSink);

        Assert.True(ordinary!.IsSuccess);
        Assert.Equal(-32001, refused!.Error!.Code);
        Assert.Empty(ordinarySink.Log);
        Assert.Empty(refusedSink.Log);
    }

    [Fact(DisplayName = "A sink that fails to start ends the call with its exception, and the method does not run")]
    public async Task DispatchStreamingAsync_StartThrows_PropagatesWithoutRunning()
    {
        var tag = NewTag();

        await Assert.ThrowsAsync<IOException>(() => DispatcherFixture.Create().DispatchStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 1, "tag": "{{tag}}"}"""), DispatcherFixture.Http(), new FailingStartSink()));

        Assert.DoesNotContain(tag, StreamTarget.Ran);
    }

    [Fact(DisplayName = "A filter sees the item type of a streaming method, and none for a method that does not stream")]
    public async Task DispatchStreamingAsync_Filter_SeesItemType()
    {
        var seen = new List<Type?>();
        var dispatcher = DispatcherFixture.Create(o => o.Filters.Add(new ItemTypeRecordingFilter(seen)));

        await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 0, "tag": "{{NewTag()}}"}"""), DispatcherFixture.Http(), new RecordingSink());
        await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Subtract", """{"minuend": 1, "subtrahend": 1}"""), DispatcherFixture.Http(), new RecordingSink());

        Assert.Equal([typeof(CountItem), null], seen);
    }

    [Theory(DisplayName = "Under the naming convention a streaming method needs an item type named {Action}Item, and a second parameter that is not a stream writer is never resolved")]
    [InlineData("Stream.Misnamed")]
    [InlineData("Stream.Pair")]
    [InlineData("Stream.ListPair")]
    [InlineData("Stream.EnumerablePair")]
    public async Task DispatchStreamingAsync_WrongSecondParameter_ReturnsMethodNotFound(string method)
    {
        var response = await DispatcherFixture.Create().DispatchStreamingAsync(
            StreamRequest(method, """{"text": "x", "minuend": 1, "subtrahend": 1}"""), DispatcherFixture.Http(), new RecordingSink());

        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, response!.Error!.Code);
    }

    [Fact(DisplayName = "A method policy that admits every method admits streaming methods, but still never a second parameter that is not a stream writer")]
    public async Task DispatchStreamingAsync_AllowAllPolicy_AdmitsStreamButNotPair()
    {
        var dispatcher = DispatcherFixture.Create(o => o.MethodPolicy = new AllowAllPolicy());

        var misnamed = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Misnamed", """{"text": "x"}"""), DispatcherFixture.Http(), new RecordingSink());
        var pair = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Pair", """{"minuend": 1, "subtrahend": 1}"""), DispatcherFixture.Http(), new RecordingSink());
        var listPair = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.ListPair", """{"text": "x"}"""), DispatcherFixture.Http(), new RecordingSink());

        Assert.True(misnamed!.IsSuccess);
        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, pair!.Error!.Code);
        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, listPair!.Error!.Code);
    }

    [Theory(DisplayName = "The ProgId rpc is reserved by JSON-RPC 2.0: it is answered with -32601 before the object factory is asked")]
    [InlineData("rpc.Subtract")]
    [InlineData("rpc.item")]
    public async Task DispatchAsync_ReservedProgId_ReturnsMethodNotFoundWithoutFactory(string method)
    {
        var factory = new RecordingFactory();
        var dispatcher = new JsonRpcDispatcher(new JsonRpcServerOptions(), factory);

        var response = await CallAsync(dispatcher, method, """{"minuend": 5, "subtrahend": 3}""");

        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, response.Error!.Code);
        Assert.Empty(factory.Asked);
    }

    [Theory(DisplayName = "Only the exact ProgId rpc is reserved; names that merely contain it are ordinary ProgIds")]
    [InlineData("RPC.Subtract")]
    [InlineData("rpc-x.Subtract")]
    public async Task DispatchAsync_ProgIdResemblingRpc_AsksFactory(string method)
    {
        var factory = new RecordingFactory();
        var dispatcher = new JsonRpcDispatcher(new JsonRpcServerOptions(), factory);

        await CallAsync(dispatcher, method, """{"minuend": 5, "subtrahend": 3}""");

        Assert.Equal([method[..method.IndexOf('.', StringComparison.Ordinal)]], factory.Asked);
    }

    private sealed class RecordingSink : IJsonRpcStreamSink
    {
        public List<string> Log { get; } = [];

        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            Log.Add("start");
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteAsync(JsonRpcRequest notification, CancellationToken cancellationToken)
        {
            Log.Add(notification.Method);
            return ValueTask.CompletedTask;
        }
    }

    // Holds the first write until the test releases it.
    private sealed class BlockingSink : IJsonRpcStreamSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Written { get; } = [];

        public ValueTask StartAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public async ValueTask WriteAsync(JsonRpcRequest notification, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Written.Add(notification.Method);
        }
    }

    // Numbers each item as it is serialized, as the payload filter's sealer does.
    private sealed class NumberingFilter : IJsonRpcFilter
    {
        public ValueTask InvokeAsync(JsonRpcRequestContext context, JsonRpcFilterDelegate next)
        {
            // Not thread-safe, as the sealer is not: the dispatcher calls it for one item at a time.
            var number = 0;
            context.StreamItemSerializer = _ => JsonSerializer.SerializeToElement(number++);
            return next(context);
        }
    }

    private sealed class ReleaseRecordingFactory : IJsonRpcObjectFactory
    {
        private readonly TestObjectFactory _inner = new();

        public List<Type> Released { get; } = [];

        public object? CreateObject(string progId, JsonRpcRequestContext context) => _inner.CreateObject(progId, context);

        public ValueTask ReleaseObjectAsync(object instance, JsonRpcRequestContext context)
        {
            Released.Add(instance.GetType());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingStartSink : IJsonRpcStreamSink
    {
        public ValueTask StartAsync(CancellationToken cancellationToken) => throw new IOException("Connection reset");

        public ValueTask WriteAsync(JsonRpcRequest notification, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class ItemTypeRecordingFilter(List<Type?> seen) : IJsonRpcFilter
    {
        public ValueTask InvokeAsync(JsonRpcRequestContext context, JsonRpcFilterDelegate next)
        {
            seen.Add(context.Method!.ItemType);
            return next(context);
        }
    }
}

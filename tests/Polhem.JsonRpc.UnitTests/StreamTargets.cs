using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.UnitTests;

public sealed record CountRequest(int Count, string Tag);

public sealed record CountItem(int Index);

public sealed record CountResponse(int Written);

public sealed record ParallelRequest(int Writers, int ItemsEach);

public sealed record ParallelItem(int Writer, int Index);

public sealed record ParallelResponse;

public sealed record FailAfterRequest(string Text);

public sealed record FailAfterItem(string Text);

public sealed record FailAfterResponse;

public sealed record KeepRequest(string Tag);

public sealed record KeepItem(int Index);

public sealed record KeepResponse;

public sealed record WaitRequest(string Tag);

public sealed record WaitItem(int Index);

public sealed record WaitResponse;

public sealed record SwallowRequest(string Tag);

public sealed record SwallowItem(int Index);

public sealed record SwallowResponse(bool WriteFailed);

public sealed record SlowRequest(int Count, int DelayMilliseconds);

public sealed record SlowItem(int Index);

public sealed record SlowResponse(int Written);

public sealed record HandshakeRequest(string Tag);

public sealed record HandshakeItem(int Index);

public sealed record HandshakeResponse;

public sealed record BigRequest(int Length);

public sealed record BigItem(string Text);

public sealed record BigResponse;

public sealed record NullsRequest(string Tag);

public sealed record NullsItem(int Index);

public sealed record NullsResponse;

public sealed record EmptyRequest(string Tag);

public sealed record EmptyItem(int Index);

public sealed record EmptyResponse;

public sealed record MisnamedRequest(string Text);

public sealed record MisnamedResponse;

public sealed record DetachedRequest(string Tag);

public sealed record DetachedItem(int Index);

public sealed record DetachedResponse;

public sealed record RacingRequest(string Tag);

public sealed record RacingItem(int Index);

public sealed record RacingResponse;

public sealed record UnawaitedRequest(string Tag);

public sealed record UnawaitedItem(int Index);

public sealed record UnawaitedResponse;

public sealed record LateRequest(string Tag);

public sealed record LateItem(int Index);

public sealed record LateResponse;

public sealed record ListPairRequest(string Text);

public sealed record ListPairItem(int Index);

public sealed record ListPairResponse;

public sealed record EnumerablePairRequest(string Text);

public sealed record EnumerablePairItem(int Index);

public sealed record EnumerablePairResponse;

/// <summary>
/// Streaming methods, and shapes next to them that must not be resolved or called. The ProgId is <c>Stream</c>.
/// </summary>
[SuppressMessage("Performance", "CA1822:Mark members as static",
    Justification = "JSON-RPC actions are called on an instance; static methods are not resolved.")]
public sealed class StreamTarget
{
    // Tests run in parallel, so a test identifies its own call by a unique tag instead of counting calls.
    public static ConcurrentBag<string> Ran { get; } = [];

    public static ConcurrentDictionary<string, IJsonRpcStream<KeepItem>> Kept { get; } = new(StringComparer.Ordinal);

    public static ConcurrentDictionary<string, bool> SawCancellation { get; } = new(StringComparer.Ordinal);

    // Set by a test when it has received the first item of Handshake, which waits for it before it goes on.
    public static ConcurrentDictionary<string, TaskCompletionSource> Received { get; } = new(StringComparer.Ordinal);

    // The writers that Racing leaves running when it returns.
    public static ConcurrentDictionary<string, Task> Writers { get; } = new(StringComparer.Ordinal);

    // Set by a test's sink once Unawaited's write has reached it.
    public static ConcurrentDictionary<string, TaskCompletionSource> InSink { get; } = new(StringComparer.Ordinal);

    public async Task<CountResponse> Count(CountRequest request, IJsonRpcStream<CountItem> stream)
    {
        Ran.Add(request.Tag);
        for (var i = 0; i < request.Count; i++)
        {
            await stream.WriteAsync(new CountItem(i));
        }
        return new CountResponse(request.Count);
    }

    public async Task<ParallelResponse> Parallel(ParallelRequest request, IJsonRpcStream<ParallelItem> stream)
    {
        var writers = Enumerable.Range(0, request.Writers).Select(writer => Task.Run(async () =>
        {
            for (var i = 0; i < request.ItemsEach; i++)
            {
                await stream.WriteAsync(new ParallelItem(writer, i));
            }
        }));
        await Task.WhenAll(writers);
        return new ParallelResponse();
    }

    public async Task<FailAfterResponse> FailAfter(FailAfterRequest request, IJsonRpcStream<FailAfterItem> stream)
    {
        await stream.WriteAsync(new FailAfterItem(request.Text));
        throw new JsonRpcErrorException(-32050, "Failed after one item");
    }

    // Waits between items, so that a call lasts longer than a timeout or a keep-alive interval.
    public async Task<SlowResponse> Slow(SlowRequest request, IJsonRpcStream<SlowItem> stream)
    {
        for (var i = 0; i < request.Count; i++)
        {
            await Task.Delay(request.DelayMilliseconds, stream.CancellationToken);
            await stream.WriteAsync(new SlowItem(i));
        }
        return new SlowResponse(request.Count);
    }

    // Writes one item, then goes on only once the test says it has received it. A transport that held the item back
    // until the response would never get that signal, and the call fails after ten seconds.
    public async Task<HandshakeResponse> Handshake(HandshakeRequest request, IJsonRpcStream<HandshakeItem> stream)
    {
        var received = Received.GetOrAdd(request.Tag, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await stream.WriteAsync(new HandshakeItem(0));
        await received.Task.WaitAsync(TimeSpan.FromSeconds(10), stream.CancellationToken);
        await stream.WriteAsync(new HandshakeItem(1));
        return new HandshakeResponse();
    }

    public async Task<BigResponse> Big(BigRequest request, IJsonRpcStream<BigItem> stream)
    {
        await stream.WriteAsync(new BigItem(new string('x', request.Length)));
        return new BigResponse();
    }

    // Writes a null item, which only a plain stream can carry.
    public async Task<NullsResponse> Nulls(NullsRequest request, IJsonRpcStream<NullsItem?> stream)
    {
        Ran.Add(request.Tag);
        await stream.WriteAsync(null);
        return new NullsResponse();
    }

    // Writes one item and returns no result, which an encrypted stream still seals in its format.
    public async Task<EmptyResponse?> Empty(EmptyRequest request, IJsonRpcStream<EmptyItem> stream)
    {
        Ran.Add(request.Tag);
        await stream.WriteAsync(new EmptyItem(0));
        return null;
    }

    // Keeps the writer, so that a test can write after the method has returned.
    public KeepResponse Keep(KeepRequest request, IJsonRpcStream<KeepItem> stream)
    {
        Kept[request.Tag] = stream;
        return new KeepResponse();
    }

    // Writes one item, then waits until the call is cancelled.
    public async Task<WaitResponse> Wait(WaitRequest request, IJsonRpcStream<WaitItem> stream)
    {
        try
        {
            await stream.WriteAsync(new WaitItem(0));
            await Task.Delay(Timeout.Infinite, stream.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            SawCancellation[request.Tag] = stream.CancellationToken.IsCancellationRequested;
            throw;
        }
        return new WaitResponse();
    }

    // Catches the failure of a write and answers as if nothing had happened.
    public async Task<SwallowResponse> Swallow(SwallowRequest request, IJsonRpcStream<SwallowItem> stream)
    {
        try
        {
            await stream.WriteAsync(new SwallowItem(0));
            return new SwallowResponse(WriteFailed: false);
        }
        catch (InvalidOperationException)
        {
            SawCancellation[request.Tag] = stream.CancellationToken.IsCancellationRequested;
            return new SwallowResponse(WriteFailed: true);
        }
    }

    // Writes from a task of its own and waits on the call's token, so that a failed write reaches the method only as
    // the cancellation of that token.
    public async Task<DetachedResponse> Detached(DetachedRequest request, IJsonRpcStream<DetachedItem> stream)
    {
        var write = Task.Run(async () => await stream.WriteAsync(new DetachedItem(0)));
        try
        {
            await Task.Delay(Timeout.Infinite, stream.CancellationToken);
        }
        finally
        {
            // Observed here, so that the failed write is not reported later as an unobserved exception.
            _ = (await Task.WhenAny(write)).Exception;
        }
        return new DetachedResponse();
    }

    // Leaves a writer that writes without pause when it returns, so that the writer races the end of the call.
    public async Task<RacingResponse> Racing(RacingRequest request, IJsonRpcStream<RacingItem> stream)
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Writers[request.Tag] = Task.Run(async () =>
        {
            for (var i = 0; ; i++)
            {
                await stream.WriteAsync(new RacingItem(i));
                first.TrySetResult();
            }
        });
        await first.Task;
        return new RacingResponse();
    }

    // Starts a write without awaiting it, and returns once the write has reached the sink.
    public async Task<UnawaitedResponse> Unawaited(UnawaitedRequest request, IJsonRpcStream<UnawaitedItem> stream)
    {
        _ = stream.WriteAsync(new UnawaitedItem(0)).AsTask();
        await InSink[request.Tag].Task.WaitAsync(TimeSpan.FromSeconds(10));
        return new UnawaitedResponse();
    }

    // Writes nothing until the test has the response headers. A server that held the headers back until the first item
    // would never let the test send that signal.
    public async Task<LateResponse> Late(LateRequest request, IJsonRpcStream<LateItem> stream)
    {
        var received = Received.GetOrAdd(request.Tag, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await received.Task.WaitAsync(TimeSpan.FromSeconds(10), stream.CancellationToken);
        await stream.WriteAsync(new LateItem(0));
        return new LateResponse();
    }

    // Not resolvable: a generic second parameter that is not a stream writer, with an item type named as the naming
    // convention expects one.
    public ListPairResponse ListPair(ListPairRequest request, IList<ListPairItem> items) => new();

    public EnumerablePairResponse EnumerablePair(EnumerablePairRequest request, IEnumerable<EnumerablePairItem> items) => new();

    // Not callable under the naming convention: the item type is not named MisnamedItem.
    public Task<MisnamedResponse> Misnamed(MisnamedRequest request, IJsonRpcStream<CountItem> stream) =>
        Task.FromResult(new MisnamedResponse());

    // Not resolvable: the second parameter is not a stream writer.
    public SubtractResponse Pair(SubtractRequest request, int extra) => new(request.Minuend - request.Subtrahend + extra);

    // An ordinary method, which a test calls through the streaming API.
    public SubtractResponse Subtract(SubtractRequest request) => new(request.Minuend - request.Subtrahend);
}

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

public sealed record MisnamedRequest(string Text);

public sealed record MisnamedResponse;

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

    // Not callable under the naming convention: the item type is not named MisnamedItem.
    public Task<MisnamedResponse> Misnamed(MisnamedRequest request, IJsonRpcStream<CountItem> stream) =>
        Task.FromResult(new MisnamedResponse());

    // Not resolvable: the second parameter is not a stream writer.
    public SubtractResponse Pair(SubtractRequest request, int extra) => new(request.Minuend - request.Subtrahend + extra);

    // An ordinary method, which a test calls through the streaming API.
    public SubtractResponse Subtract(SubtractRequest request) => new(request.Minuend - request.Subtrahend);
}

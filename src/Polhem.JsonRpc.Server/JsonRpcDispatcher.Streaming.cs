using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Polhem.JsonRpc.Server;

public sealed partial class JsonRpcDispatcher
{
    private const string StreamingRequiredReason = "streaming-required";
    private const string StreamingInBatchReason = "streaming-not-allowed-in-batch";

    /// <summary>
    /// Runs one request for a caller that can receive a stream: the items of a streaming method go to
    /// <paramref name="sink"/> as <c>rpc.item</c> notifications before the response is returned.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="transport">What the transport knows about the call.</param>
    /// <param name="sink">Where the notifications go.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>
    /// The response, or <c>null</c> for a notification. A method that does not stream is run without calling the sink,
    /// but a filter may still answer it in the form of a stream, because <see cref="JsonRpcRequestContext.AcceptsStream"/>
    /// is true: the payload envelope seals its result as the end of a stream of no items. A streaming method called as a
    /// notification is not run, because nobody would read what it produced.
    /// </returns>
    /// <remarks>
    /// The sink's <see cref="IJsonRpcStreamSink.StartAsync"/> is called only when a streaming method is about to run.
    /// An exception the sink throws cancels the call and propagates from this method; see
    /// <see cref="IJsonRpcStreamSink"/>.
    /// </remarks>
    public async Task<JsonRpcResponse?> DispatchStreamingAsync(JsonRpcRequest request, JsonRpcTransportInfo transport,
        IJsonRpcStreamSink sink, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(sink);
        using var stream = new JsonRpcStreamState(request.Id, sink, cancellationToken);
        return await DispatchCoreAsync(request, transport, messageItems: null, stream, inBatch: false, stream.Token).ConfigureAwait(false);
    }

    // A streaming method runs only for a single request whose caller can receive its items. A notification has no
    // caller to receive them, so it is refused as well; the refusal is not answered, as no error of a notification is.
    private void ThrowIfCannotStream(JsonRpcRequestContext context, bool inBatch)
    {
        if (context.Method!.ItemType is null) { return; }
        if (inBatch) { throw StreamingRefused(StreamingInBatchReason); }
        if (context.Stream is null || context.Request.IsNotification) { throw StreamingRefused(StreamingRequiredReason); }
        if (_filterUnawareOfItems is { } filter)
        {
            // Answered as an internal error, so the caller learns nothing of the server's packages; the message is for
            // the host's exception mapper and logs.
            throw new InvalidOperationException(
                $"{filter} cannot encrypt the items of a streamed call, and would send them unencrypted. Upgrade " +
                $"{PayloadServerAssembly} together with Polhem.JsonRpc.Server.");
        }
    }

    // Polhem.JsonRpc.Payload.Server before 1.3 knows nothing of items: its filter seals the result of a streamed call and
    // leaves every item as the method wrote it, so an encrypted call would stream in plain text (ADR-005, decision 7).
    // The package ranges let it run under a later server, so the dispatcher refuses streaming methods while it is a filter.
    private const string PayloadServerAssembly = "Polhem.JsonRpc.Payload.Server";
    // All four parts, so that 1.3.0.0 compares equal to it: Version(1, 3) leaves the build and revision undefined, below 0.
    private static readonly Version s_itemsSealedSince = new(1, 3, 0, 0);

    internal static string? FindFilterUnawareOfItems(IEnumerable<IJsonRpcFilter> filters) => filters
        .Select(filter => filter.GetType().Assembly.GetName())
        .Where(name => string.Equals(name.Name, PayloadServerAssembly, StringComparison.Ordinal)
            && name.Version is { } version && version < s_itemsSealedSince)
        .Select(name => $"{name.Name} {name.Version}")
        .FirstOrDefault();

    private static JsonRpcErrorException StreamingRefused(string reason)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("reason", reason);
            writer.WriteEndObject();
        }
        using var data = JsonDocument.Parse(buffer.WrittenMemory);
        return new JsonRpcErrorException(JsonRpcErrorCodes.InvalidRequest, InvalidRequestMessage, data.RootElement.Clone());
    }

    [UnconditionalSuppressMessage("Trimming", "IL2055",
        Justification = "The constructor requires unreferenced code; the item type comes from the method's own signature.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "The constructor requires dynamic code.")]
    private async ValueTask<(object? Value, Type? ValueType)> InvokeStreamingMethodAsync(JsonRpcRequestContext context, object? argument)
    {
        var method = context.Method!;
        var state = context.Stream!;
        var writerType = typeof(JsonRpcStream<>).MakeGenericType(method.ItemType!);
        var writer = Activator.CreateInstance(writerType, state, _serializerOptions.GetTypeInfo(method.ItemType!))!;
        state.ItemSerializer = context.StreamItemSerializer;
        try
        {
            await state.StartAsync().ConfigureAwait(false);
            return await InvokeMethodAsync(method.MethodInfo, method.Instance, [argument, writer]).ConfigureAwait(false);
        }
        finally
        {
            await state.CompleteAsync().ConfigureAwait(false);
        }
    }
}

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
        ThrowIfItemsWouldGoUnsealed(_filterUnawareOfItems ?? _findOutdatedPayloadServer());
    }

    // Polhem.JsonRpc.Payload.Server before 1.3 would send the items of an encrypted call unencrypted (see
    // OutdatedPayloadServer). Its filter in the pipeline, or the package loaded in the process, refuses streaming methods:
    // checked before the filters, and again right before the method runs, by which time a filter that wraps the payload
    // filter in one of the host's own has loaded the package.
    private static void ThrowIfItemsWouldGoUnsealed(string? outdated)
    {
        if (outdated is null) { return; }
        // Answered as an internal error, so the caller learns nothing of the server's packages; the message is for the
        // host's exception mapper and logs.
        throw new InvalidOperationException(
            $"{outdated} cannot encrypt the items of a streamed call, and would send them unencrypted. Upgrade every " +
            "Polhem.JsonRpc package together.");
    }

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
        ThrowIfItemsWouldGoUnsealed(_findOutdatedPayloadServer());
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

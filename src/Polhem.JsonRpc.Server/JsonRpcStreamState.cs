using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Polhem.JsonRpc.Server;

/// <summary>
/// The state of one streamed call: the sink its items go to, the order they are written in, whether the method has
/// completed, and the failure of the sink, if any.
/// </summary>
internal sealed class JsonRpcStreamState : IDisposable
{
    internal const string ItemMethod = "rpc.item";

    private readonly IJsonRpcStreamSink _sink;
    private readonly JsonRpcId _id;
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationToken _token;
    // NOTE: never disposed. A writer the method left running may still hold the gate, or wait for it, when the call
    // ends; disposing it then would replace the InvalidOperationException that writer is owed with an
    // ObjectDisposedException. This class does not read its AvailableWaitHandle, and without one a SemaphoreSlim holds
    // nothing to dispose.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _completed;

    public JsonRpcStreamState(JsonRpcId id, IJsonRpcStreamSink sink, CancellationToken cancellationToken)
    {
        _id = id;
        _sink = sink;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Read once here: the source is disposed when the call ends, and reading its token afterwards would throw.
        _token = _cancellation.Token;
    }

    /// <summary>
    /// Gets the token of the call: cancelled when the caller's token is, or when the sink fails. It can still be read
    /// after the call has ended.
    /// </summary>
    public CancellationToken Token => _token;

    /// <summary>
    /// Gets the exception the sink threw, or <c>null</c>. Once it is set the call is cancelled, and the dispatcher
    /// throws it instead of answering.
    /// </summary>
    public Exception? Failure { get; private set; }

    public async ValueTask StartAsync()
    {
        try
        {
            await _sink.StartAsync(Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Fail(ex);
            throw;
        }
    }

    /// <summary>
    /// Gets or sets what turns an item into the value of its notification, or <c>null</c> to serialize it as it is;
    /// see <see cref="JsonRpcRequestContext.StreamItemSerializer"/>.
    /// </summary>
    public Func<object?, JsonElement>? ItemSerializer { get; set; }

    // The item is serialized inside the gate, so a serializer that numbers the items numbers them in the order they
    // are sent.
    public async ValueTask WriteAsync(object? item, JsonTypeInfo typeInfo)
    {
        ThrowIfCompleted();
        await _gate.WaitAsync(Token).ConfigureAwait(false);
        try
        {
            ThrowIfCompleted();
            Token.ThrowIfCancellationRequested();
            var value = ItemSerializer is { } serialize ? serialize(item) : JsonSerializer.SerializeToElement(item, typeInfo);
            var notification = new JsonRpcRequest(ItemMethod, ItemParams(value));
            try
            {
                await _sink.WriteAsync(notification, Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // NOTE: whatever the sink throws means the caller cannot be reached any more, so it is kept for the
                // dispatcher to throw and the method is cancelled; the method still sees the exception here.
                Fail(ex);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Marks the method as completed once any write in progress has finished, so that the response comes after every
    /// item and a later write throws.
    /// </summary>
    public async ValueTask CompleteAsync()
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _completed = true;
        _gate.Release();
    }

    public void Dispose() => _cancellation.Dispose();

    private void ThrowIfCompleted()
    {
        if (_completed)
        {
            throw new InvalidOperationException("The streaming method has completed, so it can write no more items.");
        }
    }

    private void Fail(Exception exception)
    {
        Failure ??= exception;
        _cancellation.Cancel();
    }

    private JsonElement ItemParams(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("id");
            switch (_id.Kind)
            {
                case JsonRpcIdKind.String:
                    writer.WriteStringValue(_id.StringValue);
                    break;
                case JsonRpcIdKind.Number:
                    writer.WriteNumberValue(_id.NumberValue);
                    break;
                default:
                    writer.WriteNullValue();
                    break;
            }
            writer.WritePropertyName("value");
            value.WriteTo(writer);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

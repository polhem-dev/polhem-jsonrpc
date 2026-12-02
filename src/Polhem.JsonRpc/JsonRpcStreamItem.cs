using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Polhem.JsonRpc;

/// <summary>
/// The notification that carries one item of a streamed call: method <c>rpc.item</c>, with <c>params</c> holding the
/// <c>id</c> of the request and the item as <c>value</c> (ADR-005, decision 2).
/// </summary>
/// <remarks>
/// The server writes items with <see cref="Create(JsonRpcId, object, JsonTypeInfo)"/> or, for an item it has already
/// turned into JSON, <see cref="Create(JsonRpcId, JsonElement)"/>, and the client reads them with
/// <see cref="ReadValue"/>, so both ends share one definition of the wire. A transport of its own uses them the same way.
/// </remarks>
public static class JsonRpcStreamItem
{
    /// <summary>The method of an item notification. JSON-RPC 2.0 reserves names that start with <c>rpc.</c>.</summary>
    public const string Method = "rpc.item";

    /// <summary>
    /// Creates the notification that carries one item of the call with the given id.
    /// </summary>
    /// <param name="id">The id of the request the item answers. An id that is neither a string nor a number is written as
    /// <c>null</c>, which <see cref="ReadValue"/> refuses.</param>
    /// <param name="value">The item.</param>
    /// <returns>The notification.</returns>
    /// <exception cref="ArgumentException"><paramref name="value"/> holds no JSON value.</exception>
    public static JsonRpcRequest Create(JsonRpcId id, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined)
        {
            throw new ArgumentException("The item holds no JSON value.", nameof(value));
        }
        return Write(id, value, static (writer, element) => element.WriteTo(writer));
    }

    /// <summary>
    /// Creates the notification that carries one item of the call with the given id, serializing the item into it
    /// directly rather than through a <see cref="JsonElement"/> of its own.
    /// </summary>
    /// <param name="id">The id of the request the item answers. An id that is neither a string nor a number is written as
    /// <c>null</c>, which <see cref="ReadValue"/> refuses.</param>
    /// <param name="value">The item.</param>
    /// <param name="typeInfo">The metadata the item is serialized with.</param>
    /// <returns>The notification.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="typeInfo"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidCastException"><paramref name="value"/> is not of the type <paramref name="typeInfo"/> describes.</exception>
    /// <exception cref="NotSupportedException">The item cannot be serialized with <paramref name="typeInfo"/>.</exception>
    public static JsonRpcRequest Create(JsonRpcId id, object? value, JsonTypeInfo typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return Write(id, (value, typeInfo), static (writer, item) => JsonSerializer.Serialize(writer, item.value, item.typeInfo));
    }

    // Each thread writes the params into a buffer and a writer it keeps, so that an item does not pay for growing a new
    // buffer. The write is synchronous, so a thread uses them for one item at a time, unless a converter of the item
    // creates another item while it is written: that one gets its own. A buffer that grew past KeptBufferBytes for a
    // large item is dropped afterwards, so that a thread does not hold it for as long as the thread lives.
    private const int KeptBufferBytes = 64 * 1024;

    [ThreadStatic] private static ArrayBufferWriter<byte>? s_buffer;
    [ThreadStatic] private static Utf8JsonWriter? s_writer;
    [ThreadStatic] private static bool s_inUse;

    private static JsonRpcRequest Write<TValue>(JsonRpcId id, TValue value, Action<Utf8JsonWriter, TValue> writeValue)
    {
        if (s_inUse) { return WriteTo(new ArrayBufferWriter<byte>(), null, id, value, writeValue); }
        s_inUse = true;
        try
        {
            var buffer = s_buffer ??= new ArrayBufferWriter<byte>(256);
            buffer.ResetWrittenCount();
            return WriteTo(buffer, s_writer ??= new Utf8JsonWriter(buffer), id, value, writeValue);
        }
        finally
        {
            if (s_buffer is { Capacity: > KeptBufferBytes })
            {
                s_buffer = null;
                s_writer = null;
            }
            s_inUse = false;
        }
    }

    private static JsonRpcRequest WriteTo<TValue>(ArrayBufferWriter<byte> buffer, Utf8JsonWriter? reused, JsonRpcId id, TValue value,
        Action<Utf8JsonWriter, TValue> writeValue)
    {
        var writer = reused ?? new Utf8JsonWriter(buffer);
        try
        {
            // Every use starts from a clean writer: the reused one still holds the state of its last item, finished or left
            // in the middle by an exception, and would refuse to write a second root value.
            writer.Reset(buffer);
            writer.WriteStartObject();
            writer.WritePropertyName("id");
            JsonRpcSerializer.WriteId(writer, id);
            writer.WritePropertyName("value");
            writeValue(writer, value);
            writer.WriteEndObject();
            writer.Flush();
        }
        finally
        {
            if (reused is null) { writer.Dispose(); }
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return new JsonRpcRequest(Method, document.RootElement.Clone());
    }

    /// <summary>
    /// Reads the item that a notification carries for the call with the given id.
    /// </summary>
    /// <param name="notification">A notification whose method is <see cref="Method"/>.</param>
    /// <param name="id">The id of the call the item must belong to.</param>
    /// <returns>The item.</returns>
    /// <exception cref="JsonException">
    /// The notification is not an item notification, or its <c>params</c> name another call or hold no <c>value</c>.
    /// </exception>
    /// <remarks>
    /// A stream may carry other notifications too. Compare the method with <see cref="Method"/> first and skip the
    /// notifications of other methods: this method takes any other method for an item the server sent wrong.
    /// </remarks>
    public static JsonElement ReadValue(JsonRpcRequest notification, JsonRpcId id)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!string.Equals(notification.Method, Method, StringComparison.Ordinal)
            || notification.Params is not { ValueKind: JsonValueKind.Object } itemParams
            || !itemParams.TryGetProperty("id", out var itemId)
            || !IsId(itemId, id)
            || !itemParams.TryGetProperty("value", out var value))
        {
            throw new JsonException("The server sent an item that does not belong to this call.");
        }
        return value;
    }

    private static bool IsId(JsonElement element, JsonRpcId id) => element.ValueKind switch
    {
        JsonValueKind.String => id.Kind == JsonRpcIdKind.String && element.ValueEquals(id.StringValue),
        JsonValueKind.Number => id.Kind == JsonRpcIdKind.Number && element.TryGetInt64(out var number) && number == id.NumberValue,
        _ => false,
    };
}
